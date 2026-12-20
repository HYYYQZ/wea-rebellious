namespace Wea.App;

internal sealed class LogoTapGate
{
    private bool pending;
    internal void ScheduleSingle() => pending = true;
    internal bool ExpireSingle()
    {
        bool result = pending;
        pending = false;
        return result;
    }
    internal bool ConsumeDouble() => ExpireSingle();
    internal void Cancel() => pending = false;
}
