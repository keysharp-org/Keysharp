#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#SingleInstance Off
#Import __Main as Main

BodyRuns(true)
OnError(KeepRunning)
Critical()
SetTimer(CheckFailure, -10)
throw Error("main body stopped")

KeepRunning(Failure, Mode) {
    if Failure.Message != "main body stopped"
        FileAppend("fail: unexpected main-body error", "*")
    return 1
}

CheckFailure() {
    Requested := Main
    FileAppend(BodyRuns() == 1 ? "pass" : "fail: a failed main body ran more than once", "*")
    ExitApp()
}

BodyRuns(Increment := false) {
    static Count := 0
    if Increment
        Count += 1
    return Count
}
