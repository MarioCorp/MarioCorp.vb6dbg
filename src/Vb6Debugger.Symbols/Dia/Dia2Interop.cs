using System.Runtime.InteropServices;

namespace Vb6Debugger.Symbols.Dia;

// ---------------------------------------------------------------------------
// Minimal, hand-authored COM definitions for the Microsoft Debug Interface
// Access (DIA) SDK. Only the methods needed to read PDB symbols and line
// mappings are declared. These interface definitions are public knowledge
// (dia2.idl ships with every Visual Studio DIA SDK).
// ---------------------------------------------------------------------------

public enum SymTagEnum
{
    SymTagNull = 0,
    SymTagExe = 1,
    SymTagCompiland = 2,
    SymTagCompilandDetails = 3,
    SymTagCompilandEnv = 4,
    SymTagFunction = 5,
    SymTagBlock = 6,
    SymTagData = 7,
    SymTagAnnotation = 8,
    SymTagLabel = 9,
    SymTagPublicSymbol = 10,
    SymTagUDT = 11,
    SymTagEnum = 12,
    SymTagFunctionType = 13,
    SymTagPointerType = 14,
    SymTagArrayType = 15,
    SymTagBaseType = 16,
    SymTagTypedef = 17,
    SymTagBaseClass = 18,
    SymTagFriend = 19,
    SymTagFunctionArgType = 20,
    SymTagFuncDebugStart = 21,
    SymTagFuncDebugEnd = 22,
    SymTagUsingNamespace = 23,
    SymTagVTableShape = 24,
    SymTagVTable = 25,
    SymTagCustom = 26,
    SymTagThunk = 27,
    SymTagCustomType = 28,
    SymTagManagedType = 29,
    SymTagDimension = 30
}

[ComImport]
[Guid("79F1BB5F-B66E-48E5-B6A9-1545C323CA3D")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDiaDataSource
{
    [PreserveSig] int get_lastError([MarshalAs(UnmanagedType.BStr)] out string pRetVal);
    [PreserveSig] int loadDataFromPdb([MarshalAs(UnmanagedType.LPWStr)] string dabPath);
    [PreserveSig] int loadAndValidateDataFromPdb([MarshalAs(UnmanagedType.LPWStr)] string dabPath, [In] ref Guid pcsig70, uint sig, uint age);
    [PreserveSig] int loadDataForExe([MarshalAs(UnmanagedType.LPWStr)] string dabPath, [MarshalAs(UnmanagedType.LPWStr)] string pdbPath, [MarshalAs(UnmanagedType.Interface)] IDiaReadExeAtOffsetCallback pcbReadExeAtOffset, [MarshalAs(UnmanagedType.Interface)] IDiaReadExeAtRVACallback pcbReadExeAtRVA);
    [PreserveSig] int loadDataFromIStream([MarshalAs(UnmanagedType.Interface)] object pIStream);
    [PreserveSig] int openSession(out IntPtr ppSession);
}

internal sealed class LegacyDiaSession : IDisposable
{
    private readonly IntPtr _session;

    private LegacyDiaSession(IntPtr session) => _session = session;

    public static LegacyDiaSession FromPointer(IntPtr session)
    {
        if (session == IntPtr.Zero) throw new ArgumentNullException(nameof(session));
        return new LegacyDiaSession(session);
    }

    public int get_globalScope(out IDiaSymbol symbol) => InvokeSymbol(5, out symbol);

    public int findChildren(IDiaSymbol parent, SymTagEnum symtag, string name, uint compareFlags, out object result) =>
        InvokeChildren(parent, symtag, name, compareFlags, out result);

    public int findSymbolByRVA(uint rva, SymTagEnum symtag, out IDiaSymbol symbol) =>
        InvokeSymbolByRva(rva, symtag, out symbol);

    public int findSymbolByVA(ulong va, SymTagEnum symtag, out IDiaSymbol symbol) =>
        InvokeSymbolByVa(va, symtag, out symbol);

    public int findLinesByRVA(uint rva, uint count, out object result) =>
        InvokeLinesByRva(rva, count, out result);

    public int findLinesByVA(ulong va, uint count, out object result) =>
        InvokeLinesByVa(va, count, out result);

    public int findLinesByName(string name, uint flags, IDiaSymbol parent, out object result) =>
        InvokeLinesByName(name, flags, parent, out result);

    public int findLinesByLinenum(IDiaSymbol compiland, string file, uint line, uint column, out object result) =>
        InvokeLinesByLinenum(compiland, file, line, column, out result);

    private int InvokeSymbol(int slot, out IDiaSymbol symbol)
    {
        var fn = GetDelegate<GetGlobalScopeProc>(slot);
        int hr = fn(_session, out IntPtr result);
        symbol = null!;
        if (hr == 0 && result != IntPtr.Zero)
        {
            symbol = (IDiaSymbol)Marshal.GetTypedObjectForIUnknown(result, typeof(IDiaSymbol));
            Marshal.Release(result);
        }
        return hr;
    }

    private int InvokeSymbolByRva(uint rva, SymTagEnum symtag, out IDiaSymbol symbol)
    {
        var fn = GetDelegate<FindSymbolByRvaProc>(14);
        int hr = fn(_session, rva, symtag, out IntPtr result);
        symbol = null!;
        if (hr == 0 && result != IntPtr.Zero)
        {
            symbol = (IDiaSymbol)Marshal.GetTypedObjectForIUnknown(result, typeof(IDiaSymbol));
            Marshal.Release(result);
        }
        return hr;
    }

    private int InvokeSymbolByVa(ulong va, SymTagEnum symtag, out IDiaSymbol symbol)
    {
        var fn = GetDelegate<FindSymbolByVaProc>(15);
        int hr = fn(_session, va, symtag, out IntPtr result);
        symbol = null!;
        if (hr == 0 && result != IntPtr.Zero)
        {
            symbol = (IDiaSymbol)Marshal.GetTypedObjectForIUnknown(result, typeof(IDiaSymbol));
            Marshal.Release(result);
        }
        return hr;
    }

    private int InvokeChildren(IDiaSymbol parent, SymTagEnum symtag, string name, uint compareFlags, out object result)
    {
        var fn = GetDelegate<FindChildrenProc>(8);
        int hr = fn(_session, parent, symtag, name, compareFlags, out IntPtr resultPtr);
        result = null!;
        if (hr == 0 && resultPtr != IntPtr.Zero)
        {
            result = Marshal.GetObjectForIUnknown(resultPtr);
            Marshal.Release(resultPtr);
        }
        return hr;
    }

    private int InvokeLinesByRva(uint rva, uint count, out object result)
    {
        var fn = GetDelegate<FindLinesByRvaProc>(20);
        int hr = fn(_session, rva, count, out IntPtr resultPtr);
        result = null!;
        if (hr == 0 && resultPtr != IntPtr.Zero)
        {
            result = Marshal.GetObjectForIUnknown(resultPtr);
            Marshal.Release(resultPtr);
        }
        return hr;
    }

    private int InvokeLinesByVa(ulong va, uint count, out object result)
    {
        var fn = GetDelegate<FindLinesByVaProc>(17);
        int hr = fn(_session, va, count, out IntPtr resultPtr);
        result = null!;
        if (hr == 0 && resultPtr != IntPtr.Zero)
        {
            result = Marshal.GetObjectForIUnknown(resultPtr);
            Marshal.Release(resultPtr);
        }
        return hr;
    }

    private int InvokeLinesByName(string name, uint flags, IDiaSymbol parent, out object result)
    {
        var fn = GetDelegate<FindLinesByNameProc>(18);
        int hr = fn(_session, name, flags, parent, out IntPtr resultPtr);
        result = null!;
        if (hr == 0 && resultPtr != IntPtr.Zero)
        {
            result = Marshal.GetObjectForIUnknown(resultPtr);
            Marshal.Release(resultPtr);
        }
        return hr;
    }

    private int InvokeLinesByLinenum(IDiaSymbol compiland, string file, uint line, uint column, out object result)
    {
        var fn = GetDelegate<FindLinesByLinenumProc>(19);
        int hr = fn(_session, compiland, file, line, column, out IntPtr resultPtr);
        result = null!;
        if (hr == 0 && resultPtr != IntPtr.Zero)
        {
            result = Marshal.GetObjectForIUnknown(resultPtr);
            Marshal.Release(resultPtr);
        }
        return hr;
    }

    private T GetDelegate<T>(int slot) where T : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(_session);
        IntPtr function = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(function);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetGlobalScopeProc(IntPtr self, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FindChildrenProc(IntPtr self, [MarshalAs(UnmanagedType.Interface)] IDiaSymbol parent,
        SymTagEnum symtag, [MarshalAs(UnmanagedType.LPWStr)] string name, uint compareFlags, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FindSymbolByRvaProc(IntPtr self, uint rva, SymTagEnum symtag, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FindSymbolByVaProc(IntPtr self, ulong va, SymTagEnum symtag, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FindLinesByRvaProc(IntPtr self, uint rva, uint count, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FindLinesByVaProc(IntPtr self, ulong va, uint count, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FindLinesByNameProc(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string name,
        uint flags, [MarshalAs(UnmanagedType.Interface)] IDiaSymbol parent, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FindLinesByLinenumProc(IntPtr self, [MarshalAs(UnmanagedType.Interface)] IDiaSymbol compiland,
        [MarshalAs(UnmanagedType.LPWStr)] string? file, uint line, uint column, out IntPtr result);

    public void Dispose() => Marshal.Release(_session);
}

[ComImport]
[Guid("EA2A47E2-2012-45C8-A259-BA3B9BE18359")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDiaReadExeAtOffsetCallback
{
    [PreserveSig] int ReadExecutableAt(long filepos, [Out] byte[] pBuffer, int cbRequested, out int pcbRead);
}

[ComImport]
[Guid("06FC93EF-4864-424A-B2E9-9A5DF04A222F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDiaReadExeAtRVACallback
{
    [PreserveSig] int ReadExecutableAtRVA(int relativeVirtualAddress, [Out] byte[] pBuffer, int cbRequested, out int pcbRead);
}

[ComImport]
[Guid("6FC5D63F-011E-40C2-8DD2-E6486E9D6B68")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDiaSession
{
    [PreserveSig] int get_loadAddress(ref long pRetVal);
    [PreserveSig] int put_loadAddress(long newVal);
    [PreserveSig] int get_globalScope([MarshalAs(UnmanagedType.Interface)] out IDiaSymbol pRetVal);
    [PreserveSig] int getEnumTables([MarshalAs(UnmanagedType.Interface)] out object ppEnumTables);
    [PreserveSig] int getSymbolsByAddr([MarshalAs(UnmanagedType.Interface)] out object ppEnumSymbolsByAddr);
    [PreserveSig] int findChildren([MarshalAs(UnmanagedType.Interface)] IDiaSymbol parent, SymTagEnum symtag, [MarshalAs(UnmanagedType.LPWStr)] string name, uint compareFlags, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findChildrenEx([MarshalAs(UnmanagedType.Interface)] IDiaSymbol parent, SymTagEnum symtag, [MarshalAs(UnmanagedType.LPWStr)] string name, uint compareFlags, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findChildrenExByAddr([MarshalAs(UnmanagedType.Interface)] IDiaSymbol parent, SymTagEnum symtag, [MarshalAs(UnmanagedType.LPWStr)] string name, uint compareFlags, uint isect, uint offset, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findChildrenExByVA([MarshalAs(UnmanagedType.Interface)] IDiaSymbol parent, SymTagEnum symtag, [MarshalAs(UnmanagedType.LPWStr)] string name, uint compareFlags, ulong va, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findChildrenExByRVA([MarshalAs(UnmanagedType.Interface)] IDiaSymbol parent, SymTagEnum symtag, [MarshalAs(UnmanagedType.LPWStr)] string name, uint compareFlags, uint rva, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findSymbolByAddr(uint isect, uint offset, SymTagEnum symtag, [MarshalAs(UnmanagedType.Interface)] out IDiaSymbol ppSymbol);
    [PreserveSig] int findSymbolByRVA(uint relativeVirtualAddress, SymTagEnum symtag, [MarshalAs(UnmanagedType.Interface)] out IDiaSymbol ppSymbol);
    [PreserveSig] int findSymbolByVA(ulong va, SymTagEnum symtag, [MarshalAs(UnmanagedType.Interface)] out IDiaSymbol ppSymbol);
    [PreserveSig] int findSymbolsByRVAEx(uint relativeVirtualAddress, SymTagEnum symtag, [MarshalAs(UnmanagedType.Interface)] out object ppResult, ref long pDisplacement);
    [PreserveSig] int findLinesByVA(ulong va, uint count, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findLinesByName([MarshalAs(UnmanagedType.LPWStr)] string name, uint flags, [MarshalAs(UnmanagedType.Interface)] IDiaSymbol parent, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findLinesByLinenum([MarshalAs(UnmanagedType.Interface)] IDiaSymbol compiland, [MarshalAs(UnmanagedType.LPWStr)] string file, uint line, uint column, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findLinesByRVA(uint relativeVirtualAddress, uint count, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findInlineeLines([MarshalAs(UnmanagedType.Interface)] IDiaSymbol parent, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findInlineeLinesByAddr([MarshalAs(UnmanagedType.Interface)] IDiaSymbol parent, uint isect, uint offset, uint length, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findInlineeLinesByRVA([MarshalAs(UnmanagedType.Interface)] IDiaSymbol parent, uint relativeVirtualAddress, uint length, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findInlineeLinesByVA(ulong va, uint length, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findInlineesByName([MarshalAs(UnmanagedType.LPWStr)] string name, uint option, [MarshalAs(UnmanagedType.Interface)] IDiaSymbol parent, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findAcceleratorInlineeLinesBySymbol([MarshalAs(UnmanagedType.Interface)] IDiaSymbol parent, [MarshalAs(UnmanagedType.LPWStr)] string name, uint option, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findSymbolsForAcceleratorPointerTag([MarshalAs(UnmanagedType.Interface)] IDiaSymbol parent, uint tagValue, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int findAcceleratorRVAAddressBySymbol([MarshalAs(UnmanagedType.Interface)] IDiaSymbol symbol, uint tagValue, out uint pRVA);
    [PreserveSig] int findAcceleratorStaticSymbols([MarshalAs(UnmanagedType.Interface)] IDiaSymbol parent, SymTagEnum symtag, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int getNumberTable([MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int getTable(uint index, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int get_loadAddressEx(ref long pRetVal);
    [PreserveSig] int findSymbolByToken(uint token, SymTagEnum symtag, [MarshalAs(UnmanagedType.Interface)] out IDiaSymbol ppSymbol);
    [PreserveSig] int findSymbolsByRVAEx2(uint rva, SymTagEnum symtag, [MarshalAs(UnmanagedType.Interface)] out object ppResult, ref long displacement);
    [PreserveSig] int findLinesByLinenumEx([MarshalAs(UnmanagedType.Interface)] IDiaSymbol compiland, [MarshalAs(UnmanagedType.LPWStr)] string file, uint line, uint column, uint flags, [MarshalAs(UnmanagedType.Interface)] out object ppResult);
    [PreserveSig] int get_supportsSymbolServer(out int pRetVal);
    [PreserveSig] int get_suppressInvalidPdbInfo(out int pRetVal);
    [PreserveSig] int put_suppressInvalidPdbInfo(int newVal);
}

[ComImport]
[Guid("CB787B2F-BD6C-4635-BA52-933126BD2DCD")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDiaSymbol
{
    [PreserveSig] int get_symIndexId(ref uint pRetVal);
    [PreserveSig] int get_symTag(ref SymTagEnum pRetVal);
    [PreserveSig] int get_name([MarshalAs(UnmanagedType.BStr)] out string pRetVal);
    [PreserveSig] int get_lexicalParent([MarshalAs(UnmanagedType.Interface)] out IDiaSymbol pRetVal);
    [PreserveSig] int get_classParent([MarshalAs(UnmanagedType.Interface)] out IDiaSymbol pRetVal);
    [PreserveSig] int get_type([MarshalAs(UnmanagedType.Interface)] out IDiaSymbol pRetVal);
    [PreserveSig] int get_dataKind(ref uint pRetVal);
    [PreserveSig] int get_locationType(ref uint pRetVal);
    [PreserveSig] int get_addressSection(ref uint pRetVal);
    [PreserveSig] int get_addressOffset(ref uint pRetVal);
    [PreserveSig] int get_relativeVirtualAddress(ref uint pRetVal);
    [PreserveSig] int get_virtualAddress(ref ulong pRetVal);
    [PreserveSig] int get_registerId(ref uint pRetVal);
    [PreserveSig] int get_offset(ref long pRetVal);
    [PreserveSig] int get_length(ref ulong pRetVal);
    [PreserveSig] int get_baseType(ref uint pRetVal);
}

[ComImport]
[Guid("CAB72C48-443B-48F5-9B0B-42F0820AB29A")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDiaEnumSymbols
{
    [PreserveSig] int get__NewEnum([MarshalAs(UnmanagedType.Interface)] out object pRetVal);
    [PreserveSig] int get_Count(ref int pRetVal);
    [PreserveSig] int Item(uint index, [MarshalAs(UnmanagedType.Interface)] out IDiaSymbol symbol);
    [PreserveSig] int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.Interface, SizeParamIndex = 0)] IDiaSymbol[] rgelt, ref uint pceltFetched);
    [PreserveSig] int Skip(uint celt);
    [PreserveSig] int Reset();
    [PreserveSig] int Clone([MarshalAs(UnmanagedType.Interface)] out object ppenum);
}

[ComImport]
[Guid("B388EB14-BE4D-421D-A8A1-6CF7AB057086")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDiaEnumLineNumbers
{
    [PreserveSig] int get__NewEnum([MarshalAs(UnmanagedType.Interface)] out object pRetVal);
    [PreserveSig] int get_Count(ref int pRetVal);
    [PreserveSig] int Item(uint index, [MarshalAs(UnmanagedType.Interface)] out IDiaLineNumber lineNumber);
    [PreserveSig] int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.Interface, SizeParamIndex = 0)] IDiaLineNumber[] rgelt, ref uint pceltFetched);
    [PreserveSig] int Skip(uint celt);
    [PreserveSig] int Reset();
    [PreserveSig] int Clone([MarshalAs(UnmanagedType.Interface)] out object ppenum);
}

[ComImport]
[Guid("A2EF5353-F5A8-4EB3-90D2-CB526ACB3CDD")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDiaLineNumber
{
    [PreserveSig] int get_compiland([MarshalAs(UnmanagedType.Interface)] out IDiaSymbol pRetVal);
    [PreserveSig] int get_sourceFile([MarshalAs(UnmanagedType.Interface)] out IDiaSourceFile pRetVal);
    [PreserveSig] int get_lineNumber(ref uint pRetVal);
    [PreserveSig] int get_lineNumberEnd(ref uint pRetVal);
    [PreserveSig] int get_columnNumber(ref uint pRetVal);
    [PreserveSig] int get_columnNumberEnd(ref uint pRetVal);
    [PreserveSig] int get_addressSection(ref uint pRetVal);
    [PreserveSig] int get_addressOffset(ref uint pRetVal);
    [PreserveSig] int get_relativeVirtualAddress(ref uint pRetVal);
    [PreserveSig] int get_virtualAddress(ref ulong pRetVal);
    [PreserveSig] int get_length(ref uint pRetVal);
    [PreserveSig] int get_sourceFileId(ref uint pRetVal);
    [PreserveSig] int get_statement(ref int pRetVal);
    [PreserveSig] int get_compilandId(ref uint pRetVal);
}

[ComImport]
[Guid("C8E449BD-3D0C-4C8E-AE0D-8D5E2E0E0C1A")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDiaSourceFile
{
    [PreserveSig] int get_uniqueId(ref uint pRetVal);
    [PreserveSig] int get_fileName([MarshalAs(UnmanagedType.BStr)] out string pRetVal);
    [PreserveSig] int get_checksumType(ref uint pRetVal);
    [PreserveSig] int get_compilands([MarshalAs(UnmanagedType.Interface)] out object ppRetVal);
    [PreserveSig] int get_checksum(uint cbData, [Out] byte[] pbData, ref uint pcbData);
}
