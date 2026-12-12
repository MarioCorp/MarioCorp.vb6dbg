using Vb6Debugger.Core.Model;

namespace Vb6Debugger.Core.Memory;

/// <summary>
/// Read-only decoding of a VB6 <c>Collection</c> (the msvbvm60 runtime class). The structure is undocumented; this layout was
/// measured on a probe whose Collection holds known items (tests/probe) and is validated on every read:
/// <code>
/// header: +0x10 count   +0x18 first node   +0x1C last node
/// node:   +0x00 Variant (16 bytes) item   +0x10 key BSTR (0 = no key)   +0x14 previous node   +0x18 next node
/// </code>
/// The whole chain is checked (links consistent in both directions, node count equal to the header count, last node equal to
/// the header's last pointer). A structure that does not fit shows no items and says so; it never shows items from a guess.
/// </summary>
public sealed partial class ProcessMemoryReader
{
    private const int CollectionCountOffset = 0x10, CollectionFirstOffset = 0x18, CollectionLastOffset = 0x1C;
    private const int CollectionNodeKeyOffset = 0x10, CollectionNodePrevOffset = 0x14, CollectionNodeNextOffset = 0x18;
    private const long MaxPlausibleCollectionCount = 100_000_000;

    /// <summary>True for the declared class names that denote the VB6 <c>Collection</c>.</summary>
    public static bool IsCollectionTypeName(string? typeName) =>
        typeName != null && (typeName.Equals("Collection", StringComparison.OrdinalIgnoreCase) || typeName.Equals("VBA.Collection", StringComparison.OrdinalIgnoreCase));

    /// <summary>The items of the Collection at <paramref name="collection"/> as a <see cref="Vb6ObjectRef"/> (a Count entry, then (1), (2), ...; keys as Key(n)).</summary>
    public Vb6ObjectRef DecodeCollection(IntPtr collection)
    {
        const string TypeName = "Collection";
        Vb6ObjectRef Fail(string why) => new()
        {
            Address = collection, TypeName = TypeName, LayoutWarning = why,
            Members = new[] { new LocalInfo { Name = "…", DataType = Vb6DataType.Unknown, Note = why, CheckLayout = false } },
        };

        if (_pointerSize != 4) return Fail("Collection decoding is implemented for 32-bit VB6 processes only");
        try
        {
            var header = ReadBytes(collection, 0x20);
            int count = BitConverter.ToInt32(header, CollectionCountOffset);
            uint first = BitConverter.ToUInt32(header, CollectionFirstOffset), last = BitConverter.ToUInt32(header, CollectionLastOffset);
            if (count < 0 || count > MaxPlausibleCollectionCount)
                return Fail($"not a recognised Collection structure (count field holds {count})");

            var members = new List<LocalInfo>
            {
                new() { Name = "Count", DataType = Vb6DataType.Long, Value = Vb6Value.Create(Vb6DataType.Long, count), Address = IntPtr.Add(collection, CollectionCountOffset), CheckLayout = false },
            };
            if (count == 0)
            {
                if (first != 0 || last != 0) return Fail("not a recognised Collection structure (empty, but the node pointers are set)");
                return new Vb6ObjectRef { Address = collection, TypeName = TypeName, Members = members };
            }

            // walk the whole chain (cheap: two small reads per node) so a wrong guess is caught; decode only the first window
            uint previous = 0, node = first;
            long visited = 0;
            var keys = new List<LocalInfo>();
            while (node != 0)
            {
                if (visited >= count) return Fail($"not a recognised Collection structure (the chain is longer than the count {count})");
                if ((node & 3) != 0) return Fail($"not a recognised Collection structure (node 0x{node:X} is not aligned)");
                var bytes = ReadBytes(new IntPtr(node), 0x20);
                uint prev = BitConverter.ToUInt32(bytes, CollectionNodePrevOffset), next = BitConverter.ToUInt32(bytes, CollectionNodeNextOffset);
                if (prev != previous) return Fail($"not a recognised Collection structure (node {visited + 1} does not link back to the node before it)");

                if (visited < MaxArrayElements)
                {
                    Vb6Value? item;
                    string? note = null;
                    try { item = ReadVariant(new IntPtr(node)); }
                    catch (InvalidOperationException ex) { item = null; note = ex.Message; }
                    members.Add(new LocalInfo
                    {
                        Name = $"({visited + 1})", DataType = item?.DataType ?? Vb6DataType.Variant, Value = item, Address = new IntPtr(node), Note = note, CheckLayout = false,
                        ObjectMembers = (item?.Raw as Vb6ArrayInfo)?.AsObjectRef(),
                    });
                    uint keyPointer = BitConverter.ToUInt32(bytes, CollectionNodeKeyOffset);
                    if (keyPointer != 0)
                    {
                        string? key = null;
                        try { if (IsPlausibleBstr(new IntPtr(keyPointer), out _)) key = ReadBstr(new IntPtr(keyPointer)); }
                        catch (InvalidOperationException) { }
                        if (key != null)
                            keys.Add(new LocalInfo { Name = $"Key({visited + 1})", DataType = Vb6DataType.String, Value = Vb6Value.Create(Vb6DataType.String, key), CheckLayout = false });
                    }
                }
                visited++;
                previous = node;
                node = next;
            }
            if (visited != count) return Fail($"not a recognised Collection structure (the chain has {visited} node(s), the count says {count})");
            if (previous != last) return Fail("not a recognised Collection structure (the last node is not the one the header points to)");

            members.AddRange(keys);
            if (count > MaxArrayElements)
                members.Add(new LocalInfo { Name = "…", DataType = Vb6DataType.Unknown, Note = $"{count - MaxArrayElements} more item(s) not shown (first {MaxArrayElements} of {count})", CheckLayout = false });
            return new Vb6ObjectRef { Address = collection, TypeName = TypeName, Members = members };
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OverflowException)
        {
            return Fail($"Collection could not be read: {ex.Message}");
        }
    }
}
