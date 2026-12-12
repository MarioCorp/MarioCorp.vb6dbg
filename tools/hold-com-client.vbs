' hold-com-client.vbs: generic COM client for the live verification harness.
'
' Creates a COM object, optionally sets properties, signals "ready", waits for the trigger
' file, then calls one method and prints the outcome. Run it with the 32-bit script host
' (SysWOW64\cscript.exe) so a 32-bit VB6 component activates in the 32-bit surrogate.
'
' Environment variables:
'   VB6_HOLD_PROGID   required  ProgID, e.g. MyProject.Customer
'   VB6_HOLD_METHOD   required  method to call after the trigger
'   VB6_HOLD_PROPS    optional  properties to set first: Name=Value;Name2=Value2 (numbers stay numeric)
'   VB6_HOLD_READY    optional  file to create when the object is ready
'   VB6_HOLD_TRIGGER  optional  file to wait for before calling the method
Option Explicit

Dim shell, fso, progId, methodName, props, readyPath, triggerPath
Set shell = CreateObject("WScript.Shell")
Set fso = CreateObject("Scripting.FileSystemObject")
progId = shell.Environment("Process")("VB6_HOLD_PROGID")
methodName = shell.Environment("Process")("VB6_HOLD_METHOD")
props = shell.Environment("Process")("VB6_HOLD_PROPS")
readyPath = shell.Environment("Process")("VB6_HOLD_READY")
triggerPath = shell.Environment("Process")("VB6_HOLD_TRIGGER")

If Len(progId) = 0 Or Len(methodName) = 0 Then
    WScript.Echo "VB6_HOLD_PROGID and VB6_HOLD_METHOD are required"
    WScript.Quit 2
End If

Dim obj, pair, parts, i
Set obj = CreateObject(progId)
WScript.Echo progId & " object ready"

If Len(props) > 0 Then
    For Each pair In Split(props, ";")
        parts = Split(pair, "=", 2)
        If UBound(parts) = 1 Then
            ' VBScript has no CallByName: build the assignment and Execute it. Names are validated first.
            If Not IsIdent(Trim(parts(0))) Then
                WScript.Echo "Invalid property name: " & parts(0)
                WScript.Quit 2
            End If
            If IsNumeric(parts(1)) Then
                Execute "obj." & Trim(parts(0)) & " = " & CStr(CDbl(parts(1)))
            Else
                Execute "obj." & Trim(parts(0)) & " = """ & Replace(parts(1), """", """""") & """"
            End If
        End If
    Next
End If

If Len(readyPath) > 0 Then fso.CreateTextFile(readyPath, True).Close
Do While Len(triggerPath) > 0
    If fso.FileExists(triggerPath) Then Exit Do
    WScript.Sleep 100
Loop

Dim result
If Not IsIdent(methodName) Then
    WScript.Echo "Invalid method name: " & methodName
    WScript.Quit 2
End If
On Error Resume Next
' VBScript has no CallByName. Execute the call; a Sub (no return value) fails the assignment form
' with error 450, so retry it as a plain statement.
Execute "result = obj." & methodName
If Err.Number = 450 Then
    Err.Clear
    Execute "obj." & methodName
End If
If Err.Number <> 0 Then
    WScript.Echo "Call error number: " & Err.Number
    WScript.Echo "Call error description: " & Err.Description
    WScript.Echo "Call error source: " & Err.Source
    Err.Clear
Else
    WScript.Echo methodName & " result: '" & result & "'"
End If
On Error GoTo 0

' Keep the object alive so the surrogate stays up. VB6_HOLD_SECONDS holds for a fixed time (use it when
' stdin is closed, for example from a background job); otherwise press Enter to release.
Dim holdSeconds
holdSeconds = shell.Environment("Process")("VB6_HOLD_SECONDS")
On Error Resume Next
If Len(holdSeconds) > 0 Then
    WScript.Sleep CLng(holdSeconds) * 1000
Else
    WScript.StdIn.ReadLine
End If
On Error GoTo 0
Set obj = Nothing

' True when the text is a plain identifier (letters, digits, underscore), so it is safe to Execute.
Function IsIdent(text)
    Dim re
    Set re = New RegExp
    re.Pattern = "^[A-Za-z_][A-Za-z0-9_]*$"
    IsIdent = re.Test(text)
End Function
