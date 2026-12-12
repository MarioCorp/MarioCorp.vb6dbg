using Vb6Debugger.Core;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>
/// Mapping of native COM-automation exception codes to the caller-visible VB6
/// Err number/name (e.g. a swallowed error-91 "Object variable ... not set").
/// </summary>
public sealed class Vb6RuntimeErrorTests
{
    [Theory]
    [InlineData(0x800A005Bu, "Err.91", "Object variable or With block variable not set")]
    [InlineData(0x800A0005u, "Err.5", "Invalid procedure call or argument")]
    [InlineData(0x800A0009u, "Err.9", "Subscript out of range")]
    [InlineData(0x800A4245u, "Err.16965", null)]
    public void Describe_MapsAutomationCodesToErrNumbers(uint code, string expectedPrefix, string? expectedName)
    {
        string? description = Vb6RuntimeError.Describe(code);
        Assert.NotNull(description);
        Assert.StartsWith(expectedPrefix, description);
        if (expectedName != null)
            Assert.Contains(expectedName, description);
    }

    [Theory]
    [InlineData(0x80000003u)] // STATUS_BREAKPOINT - not an automation error
    [InlineData(0xC0000005u)] // ACCESS_VIOLATION
    [InlineData(0u)]
    public void Describe_ReturnsNullForNonAutomationCodes(uint code)
        => Assert.Null(Vb6RuntimeError.Describe(code));
}