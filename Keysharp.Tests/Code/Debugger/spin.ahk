#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
OnExit((*) => FileAppend("OnExit ran", "*"))
OutputDebug "spinning"
SetTimer(() => ExitApp(99), -15000)
Loop
	n := A_Index
