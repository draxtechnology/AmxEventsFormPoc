using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AmxEventsFormPoc.FloorPlan;
using AmxEventsFormPoc.Models;

namespace AmxEventsFormPoc.Services;

// The kinds of event that can make a sound, highest priority first.
public enum AlarmSoundKind { Fire, PreAlarm, Fault, Disablement, Reset }

// Plays a sound at the desk when events arrive, as AMX does.  Fire and pre-alarm
// loop until the operator silences them or every one of them is accepted or clears;
// a new one sounds again even after a Silence.  Fault, disablement and reset play
// once.  Only one sound plays at a time: the highest-priority one wanted.
//
// This is to get the operator's attention.  It is supplementary: the panel's own
// sounders are the building's alarm.
//
// Each kind's sound is chosen by an Engineer (Tools > Alarm sounds...): one of
// the built-in sounds, any WAV file on the PC, or none.  Choices are kept in the
// floor plan settings (events.db), keys "Sound.<Kind>" and "Sound.Enabled".
public sealed class AlarmSounds : IDisposable
{
    public const string NoSound = "";
    public const string BuiltInPrefix = "builtin:";

    private readonly FloorPlanRepository _settings;
    private readonly Action<Stream?, bool> _play;     // (wav, loop); null stops
    private AlarmSoundKind? _looping;                  // the looping sound now playing
    private bool _silenced;                            // operator pressed Silence

    // Raised when a looping sound starts or stops, so the Silence button can follow it.
    public event Action? Changed;

    public AlarmSounds(FloorPlanRepository settings, Action<Stream?, bool>? play = null)
    {
        _settings = settings;
        _play = play ?? PlayWithSoundPlayer;
    }

    // Settings are read once and cached: an alarm shouldn't need a database read
    // (or fail to sound because one failed).
    private readonly Dictionary<string, string?> _cache = new();
    private string? Setting(string key)
    {
        if (_cache.TryGetValue(key, out var v)) return v;
        try { v = _settings.GetSetting(key); } catch { v = null; }
        _cache[key] = v;
        return v;
    }
    private void SetSetting(string key, string value)
    {
        _cache[key] = value;
        try { _settings.SetSetting(key, value); } catch { }
    }

    public bool Enabled
    {
        get => Setting("Sound.Enabled") != "0";
        set { SetSetting("Sound.Enabled", value ? "1" : "0"); if (!value) Stop(); }
    }

    public bool IsSounding => _looping != null;

    // "builtin:Siren", a WAV file path, or "" for none.
    public string GetChoice(AlarmSoundKind kind) => Setting("Sound." + kind) ?? DefaultChoice(kind);
    public void SetChoice(AlarmSoundKind kind, string choice) => SetSetting("Sound." + kind, choice ?? NoSound);

    public static string DefaultChoice(AlarmSoundKind kind) => kind switch
    {
        AlarmSoundKind.Fire => BuiltInPrefix + BuiltInSounds.AmxFire,
        AlarmSoundKind.PreAlarm => BuiltInPrefix + "Two-tone",
        AlarmSoundKind.Fault => BuiltInPrefix + "Double beep",
        AlarmSoundKind.Reset => BuiltInPrefix + "Chime",
        _ => NoSound,
    };

    public static bool Loops(AlarmSoundKind kind) => kind is AlarmSoundKind.Fire or AlarmSoundKind.PreAlarm;

    // The kind of sound an event calls for, or null.  AMX input types (as the
    // service sends them): 0 fire, 2 pre-alarm, 4 isolate, 6 test-mode fire,
    // 8 fault, 11-14 sub-address disables.
    public static AlarmSoundKind? KindFor(DraxEventRow row)
    {
        if (IsReset(row)) return AlarmSoundKind.Reset;
        if (!row.On) return null;
        return row.InputType switch
        {
            0 or 6 => AlarmSoundKind.Fire,
            2 => AlarmSoundKind.PreAlarm,
            8 => AlarmSoundKind.Fault,
            4 or (>= 11 and <= 14) => AlarmSoundKind.Disablement,
            _ => row.Family switch
            {
                "alarm" => AlarmSoundKind.Fire,
                "fault" => AlarmSoundKind.Fault,
                "isolation" => AlarmSoundKind.Disablement,
                _ => null,
            },
        };
    }

    private static bool IsReset(DraxEventRow row) =>
        row.On && (row.Type + " " + row.Text + " " + row.Text2 + " " + row.Text3).Contains("RESET", StringComparison.OrdinalIgnoreCase);

    // Events that show but make no sound: demo mode's background events, so a demo
    // isn't a string of beeps (MainForm.Demo.cs).
    public Func<DraxEventRow, bool>? Quiet { get; set; }
    private bool IsQuiet(DraxEventRow row) => Quiet?.Invoke(row) == true;

    // A new event has arrived.  `active` is every event still current (on and not
    // accepted), this one included.
    public void OnEvent(DraxEventRow row, IEnumerable<DraxEventRow> active)
    {
        if (!Enabled) return;
        if (IsQuiet(row)) { Refresh(active); return; }
        var kind = KindFor(row);
        if (kind is { } k && row.On && Loops(k))
        {
            // A new fire or pre-alarm sounds even after a Silence.
            _silenced = false;
        }
        else if (kind is { } once && !Loops(once) && row.On && _looping == null)
        {
            PlayOnce(once);
        }
        Refresh(active);
    }

    // After an accept, a clear or a reset: keep looping only while something that
    // loops is still current and hasn't been silenced.
    public void Refresh(IEnumerable<DraxEventRow> active)
    {
        AlarmSoundKind? wanted = null;
        if (Enabled && !_silenced)
        {
            var kinds = active.Where(r => r.On && !IsQuiet(r)).Select(KindFor).Where(k => k is { } x && Loops(x)).Select(k => k!.Value).ToList();
            if (kinds.Count > 0) wanted = kinds.Min();   // Fire sorts before PreAlarm
            if (wanted is { } w && !HasSound(GetChoice(w))) wanted = null;  // no sound chosen
        }
        if (wanted == _looping) return;
        _looping = wanted;
        if (wanted is { } play) _play(OpenChoice(play), true); else _play(null, false);
        Changed?.Invoke();
    }

    // The operator's Silence: stops the current sound until a new alarm arrives.
    public void Silence()
    {
        _silenced = true;
        Stop();
    }

    private void Stop()
    {
        if (_looping == null) return;
        _looping = null;
        _play(null, false);
        Changed?.Invoke();
    }

    private void PlayOnce(AlarmSoundKind kind)
    {
        var wav = OpenChoice(kind);
        if (wav != null) _play(wav, false);
    }

    // Plays a kind's chosen sound once, for the Test button.
    public void Test(string choice)
    {
        var wav = Open(choice);
        if (wav != null) _play(wav, false);
    }

    private Stream? OpenChoice(AlarmSoundKind kind) => Open(GetChoice(kind));

    private static bool HasSound(string choice) =>
        !string.IsNullOrEmpty(choice) &&
        (choice.StartsWith(BuiltInPrefix, StringComparison.Ordinal)
            ? BuiltInSounds.Names.Contains(choice.Substring(BuiltInPrefix.Length))
            : File.Exists(choice));

    public static Stream? Open(string choice)
    {
        if (string.IsNullOrEmpty(choice)) return null;
        if (choice.StartsWith(BuiltInPrefix, StringComparison.Ordinal))
        {
            var bytes = BuiltInSounds.Wav(choice.Substring(BuiltInPrefix.Length));
            return bytes == null ? null : new MemoryStream(bytes);
        }
        try { return File.Exists(choice) ? new MemoryStream(File.ReadAllBytes(choice)) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    // ------------------------------------------------------------------ playback

    private System.Media.SoundPlayer? _player;

    private void PlayWithSoundPlayer(Stream? wav, bool loop)
    {
        try
        {
            _player?.Stop();
            _player?.Dispose();
            _player = null;
            if (wav == null) return;
            _player = new System.Media.SoundPlayer(wav);
            _player.Load();
            if (loop) _player.PlayLooping(); else _player.Play();
        }
        catch (Exception)
        {
            // A bad WAV file or no sound device must never stop events being shown.
            _player = null;
        }
    }

    public void Dispose()
    {
        _player?.Stop();
        _player?.Dispose();
    }
}

// The built-in sounds: AMX's own fire sound (Sounds/AmxFire.wav, embedded; sent by
// Mike so the desk sounds the way operators know), and the rest made here: a siren,
// a two-tone for pre-alarm, a double beep for faults and a chime.  16-bit mono PCM
// WAV, made on demand (a few hundred KB at most).
public static class BuiltInSounds
{
    public const string AmxFire = "AMX fire";
    public static readonly string[] Names = { AmxFire, "Siren", "Two-tone", "Double beep", "Chime", "Bell" };
    private const int Rate = 22050;

    public static byte[]? Wav(string name)
    {
        if (name == AmxFire)
        {
            using var res = typeof(BuiltInSounds).Assembly.GetManifestResourceStream("AmxFire.wav");
            if (res == null) return null;
            using var ms = new MemoryStream();
            res.CopyTo(ms);
            return ms.ToArray();
        }
        float[]? s = name switch
        {
            "Siren" => Siren(),
            "Two-tone" => TwoTone(),
            "Double beep" => DoubleBeep(),
            "Chime" => Chime(),
            "Bell" => Bell(),
            _ => null,
        };
        return s == null ? null : ToWav(s);
    }

    // Rising and falling sweep, 600-1200 Hz, one second each way.
    private static float[] Siren()
    {
        int n = Rate * 2; var s = new float[n]; double phase = 0;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / Rate;
            double f = 600 + 600 * (t < 1 ? t : 2 - t);
            phase += 2 * Math.PI * f / Rate;
            s[i] = (float)(0.6 * Math.Sin(phase));
        }
        return s;
    }

    // 800 Hz then 600 Hz, 0.4 s each.
    private static float[] TwoTone()
    {
        var a = Tone(800, 0.4, 0.55); var b = Tone(600, 0.4, 0.55);
        return a.Concat(b).ToArray();
    }

    // Two short 1 kHz beeps, then quiet.
    private static float[] DoubleBeep()
    {
        var beep = Tone(1000, 0.12, 0.5); var gap = new float[(int)(Rate * 0.08)];
        return beep.Concat(gap).Concat(beep).Concat(new float[(int)(Rate * 0.3)]).ToArray();
    }

    // Two decaying notes, 660 Hz then 880 Hz.
    private static float[] Chime()
    {
        var a = Decay(660, 0.5); var b = Decay(880, 0.8);
        return a.Concat(b).ToArray();
    }

    // A struck bell: 1 kHz with overtones, decaying, repeated.
    private static float[] Bell()
    {
        int n = (int)(Rate * 0.5); var s = new float[n];
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / Rate, env = Math.Exp(-t * 6);
            s[i] = (float)(0.5 * env * (Math.Sin(2 * Math.PI * 1000 * t) + 0.5 * Math.Sin(2 * Math.PI * 2400 * t) + 0.25 * Math.Sin(2 * Math.PI * 3900 * t)) / 1.75);
        }
        return s;
    }

    private static float[] Tone(double f, double seconds, double amp)
    {
        int n = (int)(Rate * seconds); var s = new float[n];
        int fade = Rate / 200;   // 5 ms fades, so no clicks
        for (int i = 0; i < n; i++)
        {
            double env = Math.Min(1, Math.Min(i, n - 1 - i) / (double)fade);
            s[i] = (float)(amp * env * Math.Sin(2 * Math.PI * f * i / Rate));
        }
        return s;
    }

    private static float[] Decay(double f, double seconds)
    {
        int n = (int)(Rate * seconds); var s = new float[n];
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / Rate;
            s[i] = (float)(0.5 * Math.Exp(-t * 4) * Math.Min(1, i / (Rate / 200.0)) * Math.Sin(2 * Math.PI * f * t));
        }
        return s;
    }

    private static byte[] ToWav(float[] samples)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        int dataBytes = samples.Length * 2;
        w.Write("RIFF"u8); w.Write(36 + dataBytes); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(dataBytes);
        foreach (var v in samples) w.Write((short)Math.Clamp(v * 32767, short.MinValue, short.MaxValue));
        w.Flush();
        return ms.ToArray();
    }
}
