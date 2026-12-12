VERSION 1.0 CLASS
BEGIN
  MultiUse = -1  'True
  Persistable = 0  'NotPersistable
  DataBindingBehavior = 0  'vbNone
  DataSourceBehavior  = 0  'vbNone
  MTSTransactionMode  = 0  'NotAnMTSObject
END
Attribute VB_Name = "ProbeTypes"
Attribute VB_GlobalNameSpace = False
Attribute VB_Creatable = True
Attribute VB_PredeclaredId = False
Attribute VB_Exposed = True
Option Explicit
'
' Probe class for the vb6dbg accuracy tests. Every kind of VB6 data lives in a class member, in a known state.
' Fill() assigns them all and returns Dump(), a text rendering produced by the VB6 runtime itself (the oracle):
' one line per value: <name>|<TypeName>|<text>. The debugger must show the same values at the MARKER_FILL line.
' Calc() does the same for arguments and locals at the MARKER_CALC line.
' Nothing here is specific to any product; it only contains data of every VB6 type.
'
Implements ProbeIface

Public Enum ProbeColor
    pcZero = 0
    pcRed = 1
    pcBlue = 2
    pcBig = 100000
End Enum

Private Type tProbe
    Id As Long
    Ratio As Double
    Label As String
    Flag As Byte
    Amount As Currency
End Type

Private Type tSmall
    B1 As Byte
    B2 As Byte
    B3 As Byte
End Type

Private Type tNested
    Head As Integer
    Inner As tSmall
    Arr(1 To 3) As Integer
    FS As String * 3
    Tail As Long
End Type

Private Type tAlign
    A As Byte
    D As Double
    B As Byte
    C As Currency
    I As Integer
    V As Variant
    E As Byte
End Type

' ---- A. scalars, interleaved on purpose (alignment / packing)
Private m_byte As Byte
Private m_bool As Boolean
Private m_int As Integer
Private m_long As Long
Private m_single As Single
Private m_double As Double
Private m_cur As Currency
Private m_date As Date
Private m_byte2 As Byte
Private m_double2 As Double
Private m_str As String
Private m_strEmpty As String
Private m_strUni As String
Private m_strLong As String
Private m_afterScalars As Long

' ---- B. Variants of every subtype
Private m_vEmpty As Variant
Private m_vNull As Variant
Private m_vInt As Variant
Private m_vLong As Variant
Private m_vSingle As Variant
Private m_vDouble As Variant
Private m_vCur As Variant
Private m_vDate As Variant
Private m_vStr As Variant
Private m_vBool As Variant
Private m_vByte As Variant
Private m_vDec As Variant
Private m_vErr As Variant
Private m_vObj As Variant
Private m_vNothing As Variant
Private m_vArr As Variant
Private m_afterVariants As Long

' ---- C. Enum, user-defined Type, fixed-length string, fixed-size arrays
Private m_enumZero As ProbeColor
Private m_enumTwo As ProbeColor
Private m_enumBig As ProbeColor
Private m_udt As tProbe
Private m_afterUdt As Long
Private m_fixedStr As String * 10
Private m_afterFixedStr As Long
Private m_fixLong(1 To 5) As Long
Private m_afterFixLong As Long
Private m_fixDbl(0 To 1, 0 To 2) As Double
Private m_fixByte(3) As Byte
Private m_afterFixArrays As Long

' ---- D. dynamic arrays
Private m_dynLong() As Long
Private m_dyn2D() As Double
Private m_dyn3D() As Long
Private m_dynStr() As String
Private m_dynVar() As Variant
Private m_dynByte() As Byte
Private m_dynCur() As Currency
Private m_dynDate() As Date
Private m_dynSingle() As Single
Private m_dynBool() As Boolean
Private m_dynObj() As ProbeChild
Private m_udtArr() As tProbe
Private m_dynEmpty() As Long
Private m_afterArrays As Long

' ---- E. objects
Private m_child As ProbeChild
Private m_nothing As ProbeChild
Private m_late As Object
Private m_coll As Collection
Private m_dict As Object
Private m_afterObjects As Long
Private WithEvents m_ev As ProbeChild
Private m_afterEvents As Long

' ---- F. layout edge cases
Private m_fs3 As String * 3
Private m_byteAfterFs3 As Byte
Private m_longAfterFs3 As Long
Private m_small As tSmall
Private m_byteAfterSmall As Byte
Private m_longAfterSmall As Long
Private m_nested As tNested
Private m_afterNested As Long
Private m_fixInt(0 To 2) As Integer
Private m_fixStrArr(1 To 2) As String
Private m_fixCur(0 To 1) As Currency
Private m_afterEdge As Long
Private m_align As tAlign
Private m_afterAlign As Long

Public PublicLong As Long
Public PublicStr As String

Private m_score As Double

' ===================================================================== helpers
Private Function Txt(ByVal x As Variant) As String
    Select Case VarType(x)
        Case vbEmpty: Txt = "<Empty>"
        Case vbNull: Txt = "<Null>"
        Case vbString: Txt = x
        Case vbDate: Txt = Format$(x, "yyyy-mm-dd hh:nn:ss")
        Case vbBoolean: Txt = CStr(x)
        Case vbError: Txt = CStr(x)
        Case vbObject, vbDataObject
            If x Is Nothing Then Txt = "<Nothing>" Else Txt = "<" & TypeName(x) & ">"
        Case Else
            If (VarType(x) And vbArray) <> 0 Then Txt = "<array>" Else Txt = Trim$(Str$(x))
    End Select
End Function

Private Function V(ByVal n As String, ByVal x As Variant) As String
    V = n & "|" & TypeName(x) & "|" & Txt(x) & vbLf
End Function

Private Function DumpArr(ByVal n As String, ByVal a As Variant) As String
    Dim s As String, i As Long, j As Long, k As Long, dims As Long
    If Not IsArray(a) Then DumpArr = n & "|notarray" & vbLf: Exit Function
    On Error Resume Next
    Do
        Dim t As Long
        t = UBound(a, dims + 1)
        If Err.Number <> 0 Then Err.Clear: Exit Do
        dims = dims + 1
    Loop
    On Error GoTo 0
    Select Case dims
        Case 1
            s = n & "|dims=1|" & LBound(a, 1) & ":" & UBound(a, 1) & vbLf
            For i = LBound(a, 1) To UBound(a, 1)
                s = s & n & "(" & i & ")|" & TypeName(a(i)) & "|" & Txt(a(i)) & vbLf
            Next
        Case 2
            s = n & "|dims=2|" & LBound(a, 1) & ":" & UBound(a, 1) & "," & LBound(a, 2) & ":" & UBound(a, 2) & vbLf
            For i = LBound(a, 1) To UBound(a, 1)
                For j = LBound(a, 2) To UBound(a, 2)
                    s = s & n & "(" & i & "," & j & ")|" & TypeName(a(i, j)) & "|" & Txt(a(i, j)) & vbLf
                Next
            Next
        Case 3
            s = n & "|dims=3|" & LBound(a, 1) & ":" & UBound(a, 1) & "," & LBound(a, 2) & ":" & UBound(a, 2) & "," & LBound(a, 3) & ":" & UBound(a, 3) & vbLf
            For i = LBound(a, 1) To UBound(a, 1)
                For j = LBound(a, 2) To UBound(a, 2)
                    For k = LBound(a, 3) To UBound(a, 3)
                        s = s & n & "(" & i & "," & j & "," & k & ")|" & TypeName(a(i, j, k)) & "|" & Txt(a(i, j, k)) & vbLf
                    Next
                Next
            Next
        Case Else
            s = n & "|dims=" & dims & vbLf
    End Select
    DumpArr = s
End Function

' ===================================================================== dump of every member
Public Function Dump() As String
    Dim s As String, i As Long
    s = s & V("m_byte", m_byte) & V("m_bool", m_bool) & V("m_int", m_int) & V("m_long", m_long)
    s = s & V("m_single", m_single) & V("m_double", m_double) & V("m_cur", m_cur) & V("m_date", m_date)
    s = s & V("m_byte2", m_byte2) & V("m_double2", m_double2) & V("m_str", m_str) & V("m_strEmpty", m_strEmpty)
    s = s & V("m_strUni", m_strUni) & V("m_strLong", m_strLong) & V("m_afterScalars", m_afterScalars)
    s = s & V("m_vEmpty", m_vEmpty) & V("m_vNull", m_vNull) & V("m_vInt", m_vInt) & V("m_vLong", m_vLong)
    s = s & V("m_vSingle", m_vSingle) & V("m_vDouble", m_vDouble) & V("m_vCur", m_vCur) & V("m_vDate", m_vDate)
    s = s & V("m_vStr", m_vStr) & V("m_vBool", m_vBool) & V("m_vByte", m_vByte) & V("m_vDec", m_vDec)
    s = s & V("m_vErr", m_vErr) & V("m_vObj", m_vObj) & V("m_vNothing", m_vNothing) & V("m_afterVariants", m_afterVariants)
    s = s & DumpArr("m_vArr", m_vArr)
    s = s & V("m_enumZero", m_enumZero) & V("m_enumTwo", m_enumTwo) & V("m_enumBig", m_enumBig)
    s = s & V("m_udt.Id", m_udt.Id) & V("m_udt.Ratio", m_udt.Ratio) & V("m_udt.Label", m_udt.Label)
    s = s & V("m_udt.Flag", m_udt.Flag) & V("m_udt.Amount", m_udt.Amount) & V("m_afterUdt", m_afterUdt)
    s = s & V("m_fixedStr", m_fixedStr) & V("m_afterFixedStr", m_afterFixedStr)
    s = s & DumpArr("m_fixLong", m_fixLong) & V("m_afterFixLong", m_afterFixLong)
    s = s & DumpArr("m_fixDbl", m_fixDbl) & DumpArr("m_fixByte", m_fixByte) & V("m_afterFixArrays", m_afterFixArrays)
    s = s & DumpArr("m_dynLong", m_dynLong) & DumpArr("m_dyn2D", m_dyn2D) & DumpArr("m_dyn3D", m_dyn3D)
    s = s & DumpArr("m_dynStr", m_dynStr) & DumpArr("m_dynVar", m_dynVar) & DumpArr("m_dynByte", m_dynByte)
    s = s & DumpArr("m_dynCur", m_dynCur) & DumpArr("m_dynDate", m_dynDate) & DumpArr("m_dynSingle", m_dynSingle)
    s = s & DumpArr("m_dynBool", m_dynBool) & DumpArr("m_dynObj", m_dynObj)
    For i = LBound(m_udtArr) To UBound(m_udtArr)
        s = s & V("m_udtArr(" & i & ").Id", m_udtArr(i).Id) & V("m_udtArr(" & i & ").Label", m_udtArr(i).Label)
        s = s & V("m_udtArr(" & i & ").Amount", m_udtArr(i).Amount)
    Next
    s = s & "m_dynEmpty|unallocated" & vbLf & V("m_afterArrays", m_afterArrays)
    s = s & V("m_child", m_child) & V("m_nothing", m_nothing) & V("m_late", m_late)
    s = s & V("m_child.Describe", m_child.Describe()) & V("m_late.Describe", m_late.Describe())
    s = s & V("m_coll.Count", m_coll.Count)
    For i = 1 To m_coll.Count
        s = s & V("m_coll(" & i & ")", m_coll(i))
    Next
    s = s & V("m_dict", m_dict) & V("m_dict.Count", m_dict.Count) & V("m_dict(a)", m_dict("a")) & V("m_dict(b)", m_dict("b"))
    s = s & V("m_afterObjects", m_afterObjects) & V("m_ev", m_ev) & V("m_afterEvents", m_afterEvents)
    s = s & V("m_fs3", m_fs3) & V("m_byteAfterFs3", m_byteAfterFs3) & V("m_longAfterFs3", m_longAfterFs3)
    s = s & V("m_small.B1", m_small.B1) & V("m_small.B2", m_small.B2) & V("m_small.B3", m_small.B3)
    s = s & V("m_byteAfterSmall", m_byteAfterSmall) & V("m_longAfterSmall", m_longAfterSmall)
    s = s & V("m_nested.Head", m_nested.Head) & V("m_nested.Inner.B1", m_nested.Inner.B1) & V("m_nested.Inner.B2", m_nested.Inner.B2)
    s = s & V("m_nested.Inner.B3", m_nested.Inner.B3)
    For i = 1 To 3
        s = s & V("m_nested.Arr(" & i & ")", m_nested.Arr(i))
    Next
    s = s & V("m_nested.FS", m_nested.FS) & V("m_nested.Tail", m_nested.Tail) & V("m_afterNested", m_afterNested)
    s = s & DumpArr("m_fixInt", m_fixInt) & DumpArr("m_fixStrArr", m_fixStrArr) & DumpArr("m_fixCur", m_fixCur)
    s = s & V("m_afterEdge", m_afterEdge)
    s = s & V("m_align.A", m_align.A) & V("m_align.D", m_align.D) & V("m_align.B", m_align.B) & V("m_align.C", m_align.C)
    s = s & V("m_align.I", m_align.I) & V("m_align.V", m_align.V) & V("m_align.E", m_align.E) & V("m_afterAlign", m_afterAlign)
    s = s & V("g_long", g_long) & V("g_str", g_str) & V("g_dbl", g_dbl)
    s = s & DumpArr("g_arr", g_arr)
    s = s & V("PublicLong", PublicLong) & V("PublicStr", PublicStr) & V("m_score", m_score)
    Dump = s
End Function

' ===================================================================== fill every member, return the dump
Public Function Fill() As String
    Dim i As Long, j As Long, k As Long, sDump As String
    m_byte = 200
    m_bool = True
    m_int = -12345
    m_long = 123456789
    m_single = 3.25!
    m_double = 1234567.125#
    m_cur = 12345.6789@
    m_date = DateSerial(2026, 12, 25) + TimeSerial(13, 45, 30)
    m_byte2 = 7
    m_double2 = -0.5#
    m_str = "Probe String"
    m_strEmpty = ""
    m_strUni = "A" & ChrW(&H3A9) & ChrW(&H20AC) & "z"
    m_strLong = String$(300, "L") & "END"
    m_afterScalars = 4001

    m_vNull = Null
    m_vInt = CInt(-321)
    m_vLong = CLng(2000000000)
    m_vSingle = 1.5!
    m_vDouble = 2.718281828#
    m_vCur = 99.9901@
    m_vDate = DateSerial(2000, 2, 29)
    m_vStr = "variant text"
    m_vBool = True
    m_vByte = CByte(255)
    m_vDec = CDec("12345678901234.5678")
    m_vErr = CVErr(2042)
    Set m_child = New ProbeChild
    m_child.Init 1, "child", 0.5#, True
    Set m_vObj = m_child
    Set m_vNothing = Nothing
    m_vArr = Array(1, "two", 3.5#)
    m_afterVariants = 4002

    m_enumZero = pcZero
    m_enumTwo = pcBlue
    m_enumBig = pcBig
    m_udt.Id = 42
    m_udt.Ratio = 6.5#
    m_udt.Label = "udt label"
    m_udt.Flag = 9
    m_udt.Amount = 12.34@
    m_afterUdt = 4003
    m_fixedStr = "fixed"
    m_afterFixedStr = 4004
    For i = 1 To 5: m_fixLong(i) = i * 100: Next
    m_afterFixLong = 4005
    For i = 0 To 1: For j = 0 To 2: m_fixDbl(i, j) = i * 10 + j + 0.5#: Next: Next
    For i = 0 To 3: m_fixByte(i) = CByte(10 + i): Next
    m_afterFixArrays = 4006

    ReDim m_dynLong(0 To 4)
    For i = 0 To 4: m_dynLong(i) = 11 * (i + 1): Next
    ReDim m_dyn2D(1 To 2, 3 To 5)
    For i = 1 To 2: For j = 3 To 5: m_dyn2D(i, j) = i * 100 + j + 0.25#: Next: Next
    ReDim m_dyn3D(0 To 1, 0 To 1, 0 To 1)
    For i = 0 To 1: For j = 0 To 1: For k = 0 To 1: m_dyn3D(i, j, k) = i * 100 + j * 10 + k: Next: Next: Next
    ReDim m_dynStr(0 To 2)
    For i = 0 To 2: m_dynStr(i) = "s" & i: Next
    ReDim m_dynVar(0 To 3)
    m_dynVar(0) = CLng(1)
    m_dynVar(1) = "two"
    m_dynVar(2) = 3.5#
    m_dynVar(3) = Null
    ReDim m_dynByte(0 To 3)
    For i = 0 To 3: m_dynByte(i) = CByte(i + 1): Next
    ReDim m_dynCur(0 To 1)
    m_dynCur(0) = 1.2345@
    m_dynCur(1) = -2.5@
    ReDim m_dynDate(0 To 1)
    m_dynDate(0) = DateSerial(1999, 12, 31)
    m_dynDate(1) = DateSerial(2030, 1, 2) + TimeSerial(6, 7, 8)
    ReDim m_dynSingle(0 To 1)
    m_dynSingle(0) = 0.5!
    m_dynSingle(1) = 0.25!
    ReDim m_dynBool(0 To 2)
    m_dynBool(0) = True
    m_dynBool(1) = False
    m_dynBool(2) = True
    ReDim m_dynObj(0 To 1)
    Set m_dynObj(0) = m_child
    Set m_dynObj(1) = Nothing
    ReDim m_udtArr(0 To 1)
    m_udtArr(0).Id = 1: m_udtArr(0).Label = "first": m_udtArr(0).Amount = 1.5@
    m_udtArr(1).Id = 2: m_udtArr(1).Label = "second": m_udtArr(1).Amount = 2.5@
    m_afterArrays = 4007

    Set m_late = New ProbeChild
    m_late.Init 2, "late", 0.75#, False
    Set m_coll = New Collection
    m_coll.Add 10, "k1"
    m_coll.Add "two"
    m_coll.Add m_late
    m_coll.Add 3.5#
    Set m_dict = CreateObject("Scripting.Dictionary")
    m_dict.Add "a", 1
    m_dict.Add "b", "x"
    m_afterObjects = 4008
    Set m_ev = m_child
    m_afterEvents = 4009
    m_fs3 = "abc"
    m_byteAfterFs3 = 33
    m_longAfterFs3 = 4010
    m_small.B1 = 1: m_small.B2 = 2: m_small.B3 = 3
    m_byteAfterSmall = 44
    m_longAfterSmall = 4011
    m_nested.Head = -7
    m_nested.Inner.B1 = 11: m_nested.Inner.B2 = 12: m_nested.Inner.B3 = 13
    For i = 1 To 3: m_nested.Arr(i) = i * 1000: Next
    m_nested.FS = "xyz"
    m_nested.Tail = 99999
    m_afterNested = 4012
    For i = 0 To 2: m_fixInt(i) = -i * 11: Next
    m_fixStrArr(1) = "fs one"
    m_fixStrArr(2) = "fs two"
    m_fixCur(0) = 7.7777@
    m_fixCur(1) = -8.5@
    m_afterEdge = 4013
    m_align.A = 21: m_align.D = 2.75#: m_align.B = 22: m_align.C = 3.5@: m_align.I = 23
    m_align.V = "uv": m_align.E = 24
    m_afterAlign = 4014
    PublicLong = 5001
    PublicStr = "public string"
    m_score = 87.5#

    sDump = Dump()
    Fill = sDump                                  ' MARKER_FILL
End Function

' ===================================================================== arguments and locals
Public Function Calc(ByVal pLong As Long, ByRef pLongRef As Long, ByVal pDbl As Double, ByRef pStr As String, _
                     ByVal pStrByVal As String, ByRef pVar As Variant, ByRef pArrVar As Variant, _
                     ByVal pEnum As ProbeColor, ByVal pObj As ProbeChild, ByRef pCur As Currency, _
                     ByVal pDate As Date, ByVal pBool As Boolean, ByVal pByte As Byte, ByVal pInt As Integer, _
                     ByVal pSingle As Single, Optional ByVal pOpt As Long = 55) As String
    Dim lLong As Long, lDbl As Double, lStr As String, lCur As Currency, lDate As Date
    Dim lBool As Boolean, lByte As Byte, lInt As Integer, lSingle As Single
    Dim lVarLong As Variant, lVarStr As Variant, lVarDbl As Variant, lVarEmpty As Variant
    Dim lObj As ProbeChild, lLate As Object
    Dim lArr(1 To 3) As Long, lDyn() As String, lUdt As tProbe, lEnum As ProbeColor
    Dim i As Long, sDump As String
    Static sCount As Long
    Static sStr As String
    Static sDbl As Double

    sCount = sCount + 7777
    sStr = "static text"
    sDbl = 6543.21#
    pLongRef = pLongRef + 1000
    pStr = pStr & "!"
    lLong = pLong * 2 + 1
    lDbl = pDbl / 4#
    lStr = pStr & "-" & pStrByVal
    lCur = pCur * 2
    lDate = pDate + 1
    lBool = Not pBool
    lByte = pByte \ 2
    lInt = pInt - 1
    lSingle = pSingle * 2!
    lVarLong = lLong
    lVarStr = "v:" & lStr
    lVarDbl = lDbl
    lEnum = pEnum
    Set lObj = pObj
    Set lLate = pObj
    For i = 1 To 3: lArr(i) = i * pLong: Next
    ReDim lDyn(0 To 2)
    For i = 0 To 2: lDyn(i) = "d" & i: Next
    lUdt.Id = lLong
    lUdt.Ratio = lDbl
    lUdt.Label = lStr
    lUdt.Flag = lByte
    lUdt.Amount = lCur

    sDump = V("pLong", pLong) & V("pLongRef", pLongRef) & V("pDbl", pDbl) & V("pStr", pStr) & V("pStrByVal", pStrByVal)
    sDump = sDump & V("pVar", pVar) & DumpArr("pArrVar", pArrVar) & V("pEnum", pEnum) & V("pObj", pObj)
    sDump = sDump & V("pCur", pCur) & V("pDate", pDate) & V("pBool", pBool) & V("pByte", pByte) & V("pInt", pInt)
    sDump = sDump & V("pSingle", pSingle) & V("pOpt", pOpt)
    sDump = sDump & V("lLong", lLong) & V("lDbl", lDbl) & V("lStr", lStr) & V("lCur", lCur) & V("lDate", lDate)
    sDump = sDump & V("lBool", lBool) & V("lByte", lByte) & V("lInt", lInt) & V("lSingle", lSingle)
    sDump = sDump & V("lVarLong", lVarLong) & V("lVarStr", lVarStr) & V("lVarDbl", lVarDbl) & V("lVarEmpty", lVarEmpty)
    sDump = sDump & V("lObj", lObj) & V("lLate", lLate) & V("lEnum", lEnum) & V("sCount", sCount) & V("sStr", sStr) & V("sDbl", sDbl)
    sDump = sDump & DumpArr("lArr", lArr) & DumpArr("lDyn", lDyn)
    sDump = sDump & V("lUdt.Id", lUdt.Id) & V("lUdt.Ratio", lUdt.Ratio) & V("lUdt.Label", lUdt.Label)
    sDump = sDump & V("lUdt.Flag", lUdt.Flag) & V("lUdt.Amount", lUdt.Amount)
    Calc = sDump                                  ' MARKER_CALC
End Function

' ===================================================================== one entry point for the tests
' Calls Fill() and Calc() with natively typed variables (late-bound script clients cannot pass ByRef Long/String/Currency).
Public Function RunAll() As String
    Dim lr As Long, s As String, v As Variant, arr As Variant, cur As Currency, ch As ProbeChild, r As String
    lr = 5
    s = "arg string"
    v = 2.5#
    arr = Array(CLng(7), CLng(8), CLng(9))
    cur = 100.5@
    Set ch = New ProbeChild
    ch.Init 9, "arg child", 0.125#, True
    SetGlobals
    r = Fill()
    r = r & "=====CALC=====" & vbLf
    r = r & Calc(21, lr, 10.5#, s, "byval text", v, arr, pcBlue, ch, cur, DateSerial(2026, 3, 4) + TimeSerial(5, 6, 7), True, 201, -77, 1.25!, 66)
    RunAll = r
End Function

' ===================================================================== empty procedures
' A procedure whose body is only a comment compiles to a few bytes. On some VB6 PDBs the native DIA call findLinesByRVA faults for
' such a procedure; the debugger must read its lines without that call.
Private Sub EmptyStub(Dump As String, Filename As String)
    'WriteToFile Filename, Dump
End Sub

Public Sub EmptyPublicStub()
End Sub

' ===================================================================== properties and the interface
Public Property Get Total() As Long
    Total = m_long + m_int
End Property

Public Property Let Score(ByVal NewScore As Double)
    m_score = NewScore
End Property

Public Property Get Score() As Double
    Score = m_score
End Property

Private Function ProbeIface_IfaceName() As String
    ProbeIface_IfaceName = "probe"
End Function

Private Sub m_ev_Changed(ByVal NewValue As Long)
    m_afterEvents = NewValue
End Sub
