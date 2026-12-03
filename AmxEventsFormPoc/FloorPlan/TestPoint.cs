namespace AmxEventsFormPoc.FloorPlan;

// A device that can be given a test or demo event: its AMX point (node with the
// offset applied, as events arrive), what it is called, and the floor it is on.
public sealed record TestPoint(int Node, int Loop, int Input, string Text, string Floor, string Key)
{
    public override string ToString() =>
        (Floor.Length > 0 ? Floor + " - " : "") + Text + $"  (N{Node} L{Loop} D{Input})";
}
