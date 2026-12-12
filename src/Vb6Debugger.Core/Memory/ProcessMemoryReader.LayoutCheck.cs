using Vb6Debugger.Core.Model;

namespace Vb6Debugger.Core.Memory;

/// <summary>
/// Plausibility checks for a member layout that was derived from source (no PDB offsets). The vtable test only proves
/// the object is an instance of the component; a layout that drifted (a wrong alignment, a type of unknown size) still
/// passes it and then every later member is read from the wrong address. These checks look at what each slot holds:
/// a String slot must be 0 or a real BSTR, an object slot 0 or a pointer to something with a readable vtable, a Boolean
/// 0 or -1, a Double a finite, non-subnormal number. From the first slot that fails, that member and every later one
/// is reported as unverified instead of as a plausible-looking value.
/// </summary>
public sealed partial class ProcessMemoryReader
{
    /// <summary>
    /// True when <paramref name="bstr"/> looks like a real BSTR: 4-byte aligned, a readable even length prefix of at most
    /// 16 MB, and a zero terminator after the data. Zero (an empty string) is plausible.
    /// </summary>
    public bool IsPlausibleBstr(IntPtr bstr, out string reason)
    {
        reason = string.Empty;
        if (bstr == IntPtr.Zero) return true;
        long address = bstr.ToInt64();
        if ((address & 3) != 0) { reason = $"0x{address:X} is not 4-byte aligned"; return false; }
        try
        {
            uint byteLength = ReadUInt32(BstrHelper.GetLengthPrefixAddress(bstr));
            if (byteLength > 16 * 1024 * 1024 || (byteLength & 1) != 0)
            {
                reason = $"length prefix {byteLength} is not a valid BSTR length";
                return false;
            }
            if (ReadUInt16(IntPtr.Add(bstr, (int)byteLength)) != 0)
            {
                reason = "no zero terminator after the string data";
                return false;
            }
            return true;
        }
        catch (InvalidOperationException)
        {
            reason = $"0x{address:X} cannot be read";
            return false;
        }
    }

    /// <summary>Null when the slot holds a plausible value for <paramref name="type"/>; otherwise why it does not.</summary>
    public string? CheckSlotPlausibility(IntPtr slot, Vb6DataType type)
    {
        try
        {
            switch (type)
            {
                case Vb6DataType.String:
                    return IsPlausibleBstr(ReadPointer(slot), out string why) ? null : $"String slot does not hold a valid BSTR ({why})";
                case Vb6DataType.Object:
                {
                    IntPtr obj = ReadPointer(slot);
                    if (obj == IntPtr.Zero) return null;
                    if (obj.ToInt64() < 0x10000) return null;   // an Enum (a Long) declared in a referenced library, not drift
                    IntPtr vtable = ReadPointer(obj);
                    if (vtable == IntPtr.Zero) return "object slot points at an object with a null vtable";
                    ReadPointer(vtable);
                    return null;
                }
                case Vb6DataType.Boolean:
                {
                    short value = ReadInt16(slot);
                    return value is 0 or -1 ? null : $"Boolean slot holds {value} (VB6 uses 0 and -1)";
                }
                case Vb6DataType.Double:
                {
                    double value = ReadDouble(slot);
                    if (double.IsNaN(value) || double.IsInfinity(value)) return $"Double slot holds {value}";
                    double magnitude = Math.Abs(value);
                    if (magnitude != 0 && (magnitude < 1e-200 || magnitude > 1e200)) return $"Double slot holds an implausible magnitude ({value:G6})";
                    return null;
                }
                case Vb6DataType.Single:
                {
                    float value = ReadSingle(slot);
                    if (float.IsNaN(value) || float.IsInfinity(value)) return $"Single slot holds {value}";
                    float magnitude = Math.Abs(value);
                    if (magnitude != 0 && (magnitude < 1e-30f || magnitude > 1e30f)) return $"Single slot holds an implausible magnitude ({value:G6})";
                    return null;
                }
                case Vb6DataType.Variant:
                {
                    int baseVt = ReadUInt16(slot) & 0x0FFF;
                    return baseVt <= 36 ? null : $"Variant slot holds an unknown VARTYPE {baseVt}";
                }
                default:
                    return null;
            }
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Applies <see cref="CheckSlotPlausibility"/> in declaration order. The first failing member and everything after it
    /// become unavailable with an explanation; <paramref name="warning"/> says what failed. Members before it are kept.
    /// </summary>
    public IReadOnlyList<LocalInfo> VerifySourceLayout(IReadOnlyList<LocalInfo> decoded, out string? warning)
    {
        warning = null;
        int firstBad = -1;
        string? reason = null;
        for (int i = 0; i < decoded.Count; i++)
        {
            if (decoded[i].LayoutUnresolved) { reason = decoded[i].Note; firstBad = i; break; }
            if (!decoded[i].CheckLayout) continue;
            reason = CheckSlotPlausibility(decoded[i].Address, decoded[i].DataType);
            if (reason != null) { firstBad = i; break; }
        }
        if (firstBad < 0) return decoded;

        string first = decoded[firstBad].Name;
        warning = $"layout unverified from member '{first}': {reason}. The member offsets come from the source declaration and may be wrong from here " +
                  $"(for example an alignment or a type of a different size), so '{first}' and the {decoded.Count - firstBad - 1} member(s) after it are not shown.";
        var result = new List<LocalInfo>(decoded.Count);
        for (int i = 0; i < decoded.Count; i++)
        {
            var member = decoded[i];
            if (i < firstBad) { result.Add(member); continue; }
            result.Add(new LocalInfo
            {
                Name = member.Name,
                DataType = member.DataType,
                TypeName = member.TypeName,
                Value = null,
                Address = member.Address,
                IsByRef = member.IsByRef,
                Note = i == firstBad
                    ? $"layout unverified: {reason}"
                    : $"layout unverified (the first implausible member is '{first}'; offsets after it are not trusted)",
                ObjectMembers = null,
            });
        }
        return result;
    }
}
