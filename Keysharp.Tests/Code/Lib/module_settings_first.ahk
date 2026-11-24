#ErrorStdOut
#Warn StdOut
#Warn All, StdOut

; Imported before module_settings_second.ahk.
#Import "__Main:Owned" as Owned
OwnedDefaults() => Owned.OmitsEndChar()

#Include module_settings_first_include.ahk
^!#F14::return

#Module __Main
^!#F15::return

#Module __Main:Owned
#Import Ks { A_DefaultHotstringOmitEndChar }
#HotIf false
#Hotstring O
^!#F16::return

OmitsEndChar() => A_DefaultHotstringOmitEndChar
