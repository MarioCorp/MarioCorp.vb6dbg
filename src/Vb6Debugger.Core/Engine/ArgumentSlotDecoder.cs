using Vb6Debugger.Core.Memory;
using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Symbols;

namespace Vb6Debugger.Core.Engine;

/// <summary>
/// Procedure arguments that a VB6 PDB records as locals. A positive EBP offset is an argument by
/// construction ([EBP+4] holds the return address). The PDB gives their slots; the source
/// declaration supplies the type and whether the argument is ByVal or ByRef (a ByRef slot holds a
/// pointer to the caller's variable, so it takes one hop before the value).
/// </summary>
public static class ArgumentSlotDecoder
{
    /// <summary>
    /// True for a stack slot above the frame's saved EBP and return address. <c>Me</c> stays a local
    /// (it drives the this-pointer logic) and compiler temporaries are never arguments.
    /// </summary>
    public static bool IsArgumentSlot(LocalSymbol symbol)
    {
        if (symbol.IsInRegister || symbol.Offset < 8) return false;
        if (string.Equals(symbol.Name, "Me", StringComparison.OrdinalIgnoreCase)) return false;
        return !symbol.Name.StartsWith("unnamed_var", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The slot is [EBP+Offset], or [ESP+4+(Offset-8)] while the prologue has not run (EBP is then
    /// the caller's). <paramref name="decodeMembers"/> expands a class-typed argument (null to skip).
    /// </summary>
    public static ParameterInfo Decode(
        LocalSymbol symbol,
        ProcessMemoryReader memory,
        IReadOnlyDictionary<string, DeclaredVariable>? declarations,
        string? frameClassName,
        long ebp,
        long esp,
        bool atEntry,
        Func<IntPtr, string, Vb6ObjectRef?>? decodeMembers,
        IVb6TypeResolver? types = null)
    {
        IntPtr slot = atEntry
            ? new IntPtr(esp + 4 + (symbol.Offset - 8))
            : new IntPtr(ebp + symbol.Offset);

        DeclaredVariable? declared = null;
        declarations?.TryGetValue(symbol.Name, out declared);
        if (declared == null || !declared.IsParameter)
        {
            // Not an argument of the source procedure: for a Function this is the hidden
            // [out, retval] pointer the COM wrapper passes after the declared arguments.
            return new ParameterInfo
            {
                Name = symbol.Name,
                DataType = symbol.DataType,
                TypeName = symbol.TypeName,
                Address = slot,
                IsByRef = true,
                Note = "[out, retval] hidden return-value pointer of a Function/Property Get; not decoded (the function-named local is the return variable)",
            };
        }

        // A user-defined Type argument: the slot holds a pointer to the caller's structure.
        if (declared.TypeName != null && types?.Resolve(declared.TypeName) is { Kind: Vb6TypeKind.Udt } &&
            Vb6SourceObjectLayoutProvider.DescribeInline(declared, types) is { } udtSymbol)
        {
            try
            {
                IntPtr structure = memory.ReadPointer(slot);
                var udt = memory.DecodeInlineMember(structure, udtSymbol);
                return new ParameterInfo
                {
                    Name = symbol.Name, DataType = Vb6DataType.Udt, TypeName = declared.TypeName, Value = udt.Value, Address = structure,
                    IsByRef = true, Note = udt.Note, ObjectMembers = udt.ObjectMembers,
                };
            }
            catch (InvalidOperationException ex)
            {
                return new ParameterInfo { Name = symbol.Name, DataType = Vb6DataType.Udt, TypeName = declared.TypeName, Address = slot, IsByRef = true, Note = ex.Message };
            }
        }

        Vb6DataType type = declared.DataType;
        string? typeName = declared.TypeName;
        int deref = declared.ByVal ? 0 : 1;

        if (symbol.DataType != Vb6DataType.Unknown)
        {
            // The PDB resolved a type itself; keep it, but ByRef comes from the declaration.
            type = symbol.DataType;
            typeName = symbol.TypeName ?? typeName;
            deref = declared.ByVal ? 0 : Math.Max(1, symbol.DerefCount);
        }
        else if (declared.DataType == Vb6DataType.Unknown)
        {
            // A declared class or Enum name. The PDB pointer depth tells them apart: a class reference
            // is one pointer deeper than a value (ByVal: 1, ByRef: 2); an Enum is a Long.
            type = symbol.DerefCount >= (declared.ByVal ? 1 : 2) ? Vb6DataType.Object : Vb6DataType.Long;
        }
        else if (declared.DataType == Vb6DataType.Object && string.IsNullOrWhiteSpace(typeName))
        {
            typeName = null; // As Object: no class to expand
        }

        Vb6Value? value = memory.TryReadVb6Value(slot, type, deref, out string? error);
        Vb6ObjectRef? members = value is { Raw: IntPtr objectPointer } && objectPointer != IntPtr.Zero &&
            !string.IsNullOrWhiteSpace(typeName) &&
            !string.Equals(typeName, "Object", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(typeName, "Variant", StringComparison.OrdinalIgnoreCase)
            ? decodeMembers?.Invoke(objectPointer, typeName!)
            : (value?.Raw as Vb6ArrayInfo)?.AsObjectRef();

        return new ParameterInfo
        {
            Name = symbol.Name,
            DataType = type,
            TypeName = typeName,
            Value = value,
            Address = slot,
            IsByRef = deref > 0,
            Note = value == null ? error : null,
            ObjectMembers = members,
        };
    }
}
