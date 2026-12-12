Attribute VB_Name = "ProbeModule"
Option Explicit
'
' Standard-module variables live in the DLL's static data, not in a class instance.
'
Public g_long As Long
Public g_str As String
Public g_dbl As Double
Public g_arr(1 To 3) As Long

Public Sub SetGlobals()
    g_long = 31415
    g_str = "global text"
    g_dbl = 2.5#
    g_arr(1) = 1: g_arr(2) = 2: g_arr(3) = 3
End Sub
