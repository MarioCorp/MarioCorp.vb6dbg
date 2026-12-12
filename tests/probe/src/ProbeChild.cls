VERSION 1.0 CLASS
BEGIN
  MultiUse = -1  'True
  Persistable = 0  'NotPersistable
  DataBindingBehavior = 0  'vbNone
  DataSourceBehavior  = 0  'vbNone
  MTSTransactionMode  = 0  'NotAnMTSObject
END
Attribute VB_Name = "ProbeChild"
Attribute VB_GlobalNameSpace = False
Attribute VB_Creatable = True
Attribute VB_PredeclaredId = False
Attribute VB_Exposed = True
Option Explicit
'
' Small class used as an object member / argument of the probe. Its own members have known values too.
'
Public Event Changed(ByVal NewValue As Long)

Private m_id As Long
Private m_name As String
Private m_ratio As Double
Private m_flag As Boolean
Public PublicCount As Long

Public Sub Init(ByVal id As Long, ByVal name As String, ByVal ratio As Double, ByVal flag As Boolean)
    m_id = id
    m_name = name
    m_ratio = ratio
    m_flag = flag
    PublicCount = id * 2
End Sub

Public Function Describe() As String
    Describe = "id=" & m_id & ";name=" & m_name & ";ratio=" & Trim$(Str$(m_ratio)) & ";flag=" & CStr(m_flag) & ";pub=" & PublicCount
End Function

Public Sub Fire()
    RaiseEvent Changed(m_id)
End Sub
