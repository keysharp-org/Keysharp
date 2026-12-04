#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#SingleInstance Off
#Import __Main as Main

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
    FileAppend(Module.HasStarted(Main) ? "pass" : "fail: a failed main body lost its started status", "*")
    ExitApp()
}
