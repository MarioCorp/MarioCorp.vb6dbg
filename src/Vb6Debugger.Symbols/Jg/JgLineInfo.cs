namespace Vb6Debugger.Symbols.Jg;

/// <summary>A single line record from a legacy MSF 2.00 module line table.</summary>
public sealed record JgLineInfo(string SourceFile, int LineNumber, int Segment, uint SegmentOffset);