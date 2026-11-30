using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AmxEventsFormPoc.FloorPlan;

// Who may do what on the floor plan.  Viewing is never locked: anyone at the desk
// sees the plan, follows alarms and opens a device's details without logging on.
// Changing the plan (drawings, floors, placed devices, symbols, settings) needs an
// Engineer; managing the accounts needs an Administrator.  Ordered, so a higher
// role can do everything a lower one can.
public enum PlanRole
{
    Viewer = 0,
    Engineer = 1,
    Administrator = 2,
}

public sealed record PlanUser(string Name, PlanRole Role);

// Local accounts, kept in events.db.  Only a salted PBKDF2 hash of each password is
// stored, never the password.  A Microsoft (Azure AD / Office 365) sign-in, as
// SafeVue has, can sit in front of this later; the roles stay the same.
public sealed class PlanAccess : IDisposable
{
    public const int MinPasswordLength = 8;
    private const int Iterations = 210_000;   // PBKDF2-SHA256, OWASP's current figure

    private readonly FloorPlanRepository _repo;
    private readonly System.Windows.Forms.Timer _idleTimer = new() { Interval = 15_000 };

    public PlanUser? CurrentUser { get; private set; }
    public PlanRole Role => CurrentUser?.Role ?? PlanRole.Viewer;
    public bool CanEdit => Role >= PlanRole.Engineer;
    public bool CanManageUsers => Role >= PlanRole.Administrator;

    // Logged off automatically after this long with no keyboard or mouse use, so an
    // engineer who walks away doesn't leave the plan open to editing.
    public TimeSpan IdleLogOff { get; set; } = TimeSpan.FromMinutes(15);

    // Raised on log on, log off (including the automatic one) and account changes
    // that affect the current user.
    public event Action? Changed;

    public PlanAccess(FloorPlanRepository repo)
    {
        _repo = repo;
        if (int.TryParse(_repo.GetSetting("LogOffMinutes"), out var minutes) && minutes > 0)
            IdleLogOff = TimeSpan.FromMinutes(minutes);
        _idleTimer.Tick += (_, _) =>
        {
            if (CurrentUser != null && IdleTime() >= IdleLogOff) LogOff();
        };
    }

    public bool HasAccounts => _repo.CountUsers() > 0;

    // True and logged on if the name and password match an account.
    public bool LogOn(string name, string password)
    {
        var stored = _repo.GetUserHash(name.Trim());
        if (stored == null || !Verify(password, stored.Value.Hash)) return false;
        CurrentUser = new PlanUser(stored.Value.Name, stored.Value.Role);
        _idleTimer.Start();
        Changed?.Invoke();
        return true;
    }

    public void LogOff()
    {
        if (CurrentUser == null) return;
        CurrentUser = null;
        _idleTimer.Stop();
        Changed?.Invoke();
    }

    // The first account made is the Administrator; after that only an Administrator
    // can add accounts.  Returns an error to show, or null when done.
    public string? AddUser(string name, string password, PlanRole role)
    {
        name = name.Trim();
        if (name.Length == 0) return "Enter a name.";
        if (password.Length < MinPasswordLength) return $"The password needs at least {MinPasswordLength} characters.";
        bool first = !HasAccounts;
        if (!first && !CanManageUsers) return "Only an Administrator can add accounts.";
        if (_repo.GetUserHash(name) != null) return $"There is already an account called {name}.";
        if (first) role = PlanRole.Administrator;
        _repo.SaveUser(name, role, Hash(password));
        return null;
    }

    public string? SetPassword(string name, string password)
    {
        if (password.Length < MinPasswordLength) return $"The password needs at least {MinPasswordLength} characters.";
        bool own = CurrentUser != null && string.Equals(CurrentUser.Name, name, StringComparison.OrdinalIgnoreCase);
        if (!own && !CanManageUsers) return "Only an Administrator can change another account’s password.";
        var stored = _repo.GetUserHash(name);
        if (stored == null) return $"No account called {name}.";
        _repo.SaveUser(stored.Value.Name, stored.Value.Role, Hash(password));
        return null;
    }

    public string? SetRole(string name, PlanRole role)
    {
        if (!CanManageUsers) return "Only an Administrator can change roles.";
        var stored = _repo.GetUserHash(name);
        if (stored == null) return $"No account called {name}.";
        if (stored.Value.Role == PlanRole.Administrator && role != PlanRole.Administrator && _repo.CountAdministrators() <= 1)
            return "There must always be at least one Administrator.";
        _repo.SaveUser(stored.Value.Name, role, stored.Value.Hash);
        if (CurrentUser != null && string.Equals(CurrentUser.Name, stored.Value.Name, StringComparison.OrdinalIgnoreCase))
        {
            CurrentUser = CurrentUser with { Role = role };
            Changed?.Invoke();
        }
        return null;
    }

    public string? RemoveUser(string name)
    {
        if (!CanManageUsers) return "Only an Administrator can remove accounts.";
        var stored = _repo.GetUserHash(name);
        if (stored == null) return $"No account called {name}.";
        if (CurrentUser != null && string.Equals(CurrentUser.Name, stored.Value.Name, StringComparison.OrdinalIgnoreCase))
            return "You can’t remove the account you’re logged on with.";
        if (stored.Value.Role == PlanRole.Administrator && _repo.CountAdministrators() <= 1)
            return "There must always be at least one Administrator.";
        _repo.DeleteUser(stored.Value.Name);
        return null;
    }

    public System.Collections.Generic.List<PlanUser> Users() => _repo.GetUsers();

    // ------------------------------------------------------------- password hashes

    // "pbkdf2-sha256$<iterations>$<salt>$<hash>", base64: the iteration count is
    // stored so it can be raised later without breaking existing passwords.
    private static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    private static bool Verify(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iterations)) return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ idle time

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    // Time since the last keyboard or mouse input anywhere on the PC.
    private static TimeSpan IdleTime()
    {
        var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime));
    }

    public void Dispose() => _idleTimer.Dispose();
}
