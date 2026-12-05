#ErrorStdOut
#Warn StdOut
#Warn All, StdOut

#Module __Main
#Import "" as FirstFromMain
#Import X as FirstXFromMain
FirstContext() {
    #Include "includes/Shared.ahk"
}

#Module X
Value := "first"

#Module AHK
#Import __Init as FirstFromAhk
FirstAhkContext() {
    #Include "includes/Shared.ahk"
}

#Module __Init
AfterInit() => A_ThisModule
