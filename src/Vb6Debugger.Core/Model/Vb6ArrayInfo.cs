using System.Globalization;
using System.Text;

namespace Vb6Debugger.Core.Model;

/// <summary>One dimension of a SAFEARRAY: lower bound and element count.</summary>
public readonly record struct Vb6ArrayDimension(int LBound, uint Count)
{
    public long UBound => (long)LBound + Count - 1;
}

/// <summary>
/// A VB6 array read from the target (a SAFEARRAY, directly or inside a Variant). Only a bounded
/// window of elements is decoded: arrays can hold millions of items while the target is frozen.
/// Dimensions are listed in VB6 declaration order (the first one varies fastest in memory; the
/// SAFEARRAY descriptor stores them reversed) and elements are in memory order.
/// </summary>
public sealed class Vb6ArrayInfo
{
    /// <summary>Address of the SAFEARRAY descriptor; zero when the array is not allocated.</summary>
    public IntPtr Descriptor { get; init; }

    /// <summary>VARTYPE of one element, or -1 when the descriptor does not say.</summary>
    public int ElementVt { get; init; } = -1;

    public Vb6DataType ElementType { get; init; } = Vb6DataType.Unknown;

    /// <summary>The declared Type name of the elements of an array of user-defined Types (shown instead of <c>UDT</c>).</summary>
    public string? ElementTypeName { get; init; }

    public IReadOnlyList<Vb6ArrayDimension> Dimensions { get; init; } = Array.Empty<Vb6ArrayDimension>();

    /// <summary>Product of the dimension counts (0 when unknown).</summary>
    public long TotalElements { get; init; }

    /// <summary>Address of the element data (the descriptor's data pointer) and the size in bytes of one element, as the descriptor states them.</summary>
    public IntPtr DataPointer { get; init; }
    public int ElementSize { get; init; }

    /// <summary>For an array of user-defined Types: the decoded fields of each decoded element (parallel to <see cref="Elements"/>).</summary>
    public IReadOnlyList<Vb6ObjectRef?>? ElementObjects { get; init; }

    /// <summary>The first decoded elements in memory order; an entry is null when it could not be read.</summary>
    public IReadOnlyList<Vb6Value?> Elements { get; init; } = Array.Empty<Vb6Value?>();

    /// <summary>True when <see cref="TotalElements"/> exceeds the decoded window.</summary>
    public bool Truncated { get; init; }

    /// <summary>A VB6 variable declared as an array but not yet allocated (<c>Dim a()</c> before <c>ReDim</c>, or Erase).</summary>
    public bool Unallocated { get; init; }

    /// <summary>Why the descriptor or its data could not be (fully) read; null when everything requested was read.</summary>
    public string? Note { get; init; }

    public const int MaxPreviewChars = 200;

    /// <summary>
    /// Whether <see cref="Display"/> lists the first element values after the bounds. False prints only the
    /// type and bounds, so a stop does not copy data (personal data included) into tool output and AI logs;
    /// the elements stay reachable as children. Set per session from the <c>arrayPreview</c> launch argument.
    /// </summary>
    public static bool ShowValuesInPreview { get; set; } = true;

    /// <summary>VB6-style type text: <c>Long()</c>, or <c>Array</c> when the element type is unknown.</summary>
    public string TypeText => !string.IsNullOrEmpty(ElementTypeName) ? ElementTypeName + "()" : ElementType == Vb6DataType.Unknown ? "Array" : ElementType.ToVbTypeName() + "()";

    /// <summary>VB6 index list of the element at memory position <paramref name="flat"/>, e.g. <c>(2)</c> or <c>(1, 3)</c>.</summary>
    public string ElementName(long flat)
    {
        var parts = new string[Dimensions.Count];
        for (int d = 0; d < Dimensions.Count; d++)
        {
            long count = Dimensions[d].Count;
            long index = count == 0 ? 0 : flat % count;
            flat = count == 0 ? 0 : flat / count;
            parts[d] = ((long)Dimensions[d].LBound + index).ToString(CultureInfo.InvariantCulture);
        }
        return "(" + string.Join(", ", parts) + ")";
    }

    /// <summary>
    /// The decoded window as expandable children (one entry per element, plus a trailing entry when
    /// the array is larger than the window or could not be fully read). Null when there is nothing to show.
    /// </summary>
    public Vb6ObjectRef? AsObjectRef()
    {
        if (Unallocated || Descriptor == IntPtr.Zero || (Elements.Count == 0 && Note == null))
            return null;

        var children = new List<LocalInfo>(Elements.Count + 1);
        for (int i = 0; i < Elements.Count; i++)
        {
            var element = Elements[i];
            children.Add(new LocalInfo
            {
                Name = ElementName(i),
                DataType = element?.DataType ?? ElementType,
                Value = element,
                Note = element == null ? "element could not be read" : null,
                ObjectMembers = ElementObjects != null && i < ElementObjects.Count ? ElementObjects[i] : null,
            });
        }
        if (Truncated)
        {
            children.Add(new LocalInfo
            {
                Name = "…",
                DataType = Vb6DataType.Unknown,
                Note = $"{TotalElements - Elements.Count} more element(s) not shown (first {Elements.Count} of {TotalElements})",
            });
        }
        else if (Note != null)
        {
            children.Add(new LocalInfo { Name = "…", DataType = Vb6DataType.Unknown, Note = Note });
        }
        return new Vb6ObjectRef { Address = Descriptor, TypeName = TypeText, Members = children };
    }

    /// <summary>e.g. <c>Long(0 To 2) {10, 20, 30}</c>, <c>Variant(0 To 2, 0 To 49) {...}</c>, <c>&lt;unallocated array&gt;</c>.</summary>
    public string Display
    {
        get
        {
            if (Unallocated) return "<unallocated array>";
            if (Dimensions.Count == 0) return $"<invalid array: {Note ?? "unreadable descriptor"}>";

            var sb = new StringBuilder();
            sb.Append(!string.IsNullOrEmpty(ElementTypeName) ? ElementTypeName : ElementType == Vb6DataType.Unknown ? "Array" : ElementType.ToVbTypeName());
            sb.Append('(').Append(string.Join(", ", Dimensions.Select(d =>
                d.Count == 0 ? $"{d.LBound} To {d.LBound - 1}" : $"{d.LBound} To {d.UBound}"))).Append(')');

            if (Elements.Count > 0)
            {
                if (ShowValuesInPreview)
                    sb.Append(" {").Append(Preview()).Append('}');
                else if (Truncated)
                    sb.Append(" (first ").Append(Elements.Count).Append(" of ").Append(TotalElements).Append(" elements decoded)");
            }
            else if (Note != null)
            {
                sb.Append(" <").Append(Note).Append('>');
            }
            return sb.ToString();
        }
    }

    private string Preview()
    {
        var sb = new StringBuilder();
        bool bytes = ElementType == Vb6DataType.Byte;
        for (int i = 0; i < Elements.Count; i++)
        {
            string text = FormatElement(Elements[i], bytes);
            int separator = i == 0 ? 0 : (bytes ? 1 : 2);
            if (sb.Length + separator + text.Length > MaxPreviewChars)
            {
                sb.Append(bytes ? " " : ", ").Append('…');
                return sb.ToString();
            }
            if (i > 0) sb.Append(bytes ? " " : ", ");
            sb.Append(text);
        }
        if (Truncated) sb.Append(bytes ? " …" : ", …");
        return sb.ToString();
    }

    private static string FormatElement(Vb6Value? value, bool hexByte)
    {
        if (value == null) return "?";
        if (hexByte && value.Raw is byte b) return b.ToString("X2", CultureInfo.InvariantCulture);
        return value.DisplayValue;
    }

    /// <summary>
    /// Looks up an element by VB6 index (one value per dimension) inside the decoded window.
    /// </summary>
    public bool TryGetElement(IReadOnlyList<int> indices, out Vb6Value? value, out string error)
    {
        value = null;
        error = string.Empty;
        if (Unallocated) { error = "array is not allocated"; return false; }
        if (Dimensions.Count == 0) { error = Note ?? "array descriptor is invalid"; return false; }
        if (indices.Count != Dimensions.Count)
        {
            error = $"array has {Dimensions.Count} dimension(s), {indices.Count} index(es) given";
            return false;
        }

        long flat = 0;
        long stride = 1;
        for (int d = 0; d < Dimensions.Count; d++)
        {
            var dim = Dimensions[d];
            long offset = (long)indices[d] - dim.LBound;
            if (offset < 0 || offset >= dim.Count)
            {
                error = $"subscript out of range: index {indices[d]} not in {dim.LBound} To {dim.UBound} (dimension {d + 1})";
                return false;
            }
            flat += offset * stride;
            stride *= dim.Count;
        }

        if (flat >= Elements.Count)
        {
            error = $"element {flat} is outside the {Elements.Count} decoded element(s)";
            return false;
        }
        value = Elements[(int)flat];
        if (value == null) error = "element could not be read";
        return value != null;
    }
}
