#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#SingleInstance Off

#Module AHK
#Import AHK as Api

BodyRuns(true)
Critical()
SetTimer(CheckExit, -10)
Exit()
FileAppend("fail: Exit returned to the AHK body", "*")
ExitApp()

CheckExit() {
    Requested := Api
    FileAppend(BodyRuns() == 1 ? "pass" : "fail: AHK body ran more than once", "*")
    ExitApp()
}

BodyRuns(Increment := false) {
    static Count := 0
    if Increment
        Count += 1
    return Count
}
