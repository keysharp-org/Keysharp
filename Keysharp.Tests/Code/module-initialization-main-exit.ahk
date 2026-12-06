#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#SingleInstance Off
#Import __Main as Main

BodyRuns(true)
Critical()
SetTimer(CheckExit, -10)
Exit()
FileAppend("fail: Exit returned to the main body", "*")
ExitApp()

CheckExit() {
    Requested := Main
    FileAppend(BodyRuns() == 1 ? "pass" : "fail: main body ran more than once", "*")
    ExitApp()
}

BodyRuns(Increment := false) {
    static Count := 0
    if Increment
        Count += 1
    return Count
}
