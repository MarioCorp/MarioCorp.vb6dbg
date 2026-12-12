namespace Vb6Debugger.Core.Model;

public enum StopReason
{
    Breakpoint,
    Step,
    Pause,
    Exception,
    Entry,
}

public enum StepMode
{
    None,
    Instruction,
    Over,
    Into,
    Out,
}
