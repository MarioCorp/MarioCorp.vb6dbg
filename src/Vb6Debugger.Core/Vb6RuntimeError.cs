namespace Vb6Debugger.Core;

/// <summary>
/// Maps native first-chance exception codes to the VB6 "Err" number a caller
/// observes, so the DAP journal can preserve the caller-visible HRESULT/Err
/// when a VB6 method swallows its own runtime error (e.g. an <c>On Error</c>
/// handler around an error-91 "Object variable ... not set" failing call).
/// Pure data mapping — never touches business code and never guesses memory.
/// </summary>
public static class Vb6RuntimeError
{
    /// <summary>
    /// Human-readable <c>Err.{n}</c> description for a COM-automation HRESULT
    /// (0x800Axxxx), or null when the code is not a recognizable VB6 runtime error.
    /// The most common ones a COM caller actually surfaces are kept here.
    /// </summary>
    public static string? Describe(uint code)
    {
        if ((code & 0xFFFF0000u) != 0x800A0000u)
            return null;

        int errNumber = (int)(code & 0xFFFFu);
        if (errNumber < 1)
            return null;

        string description = errNumber switch
        {
            1 => "Application-defined or object-defined error",
            5 => "Invalid procedure call or argument",
            6 => "Overflow",
            7 => "Out of memory",
            9 => "Subscript out of range",
            10 => "This array is fixed, or temporarily locked",
            11 => "Division by zero",
            13 => "Type mismatch",
            14 => "Out of string space",
            18 => "User interrupt occurred",
            20 => "Resume without error",
            28 => "Out of stack space",
            48 => "Error in loading DLL",
            53 => "File not found",
            55 => "File already open",
            61 => "Disk full",
            70 => "Permission denied",
            75 => "Path/File access error",
            91 => "Object variable or With block variable not set",
            92 => "For loop not initialized",
            94 => "Invalid use of Null",
            424 => "Object required",
            429 => "ActiveX component can't create object",
            453 => "Specified DLL function not found",
            457 => "This key is already associated with an element of this collection",
            462 => "The remote server machine does not exist or is unavailable",
            _ => null!,
        };

        return description == null ? $"Err.{errNumber}" : $"Err.{errNumber} {description}";
    }
}