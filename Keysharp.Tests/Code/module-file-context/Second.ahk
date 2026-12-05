#ErrorStdOut
#Warn StdOut
#Warn All, StdOut

#Module AHK
#Import ":" as SecondFromAhk
#Import X as SecondXFromAhk
SecondAhkContext() {
    #Include "includes/Shared.ahk"
}

#Module X
Value := "second"

#Module __Main
#Import __Init as SecondFromMain
SecondContext() {
    #Include "includes/Shared.ahk"
}

#Module __Init
AfterInit() => A_ThisModule
