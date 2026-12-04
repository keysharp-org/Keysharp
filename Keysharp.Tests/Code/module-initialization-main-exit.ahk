#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#SingleInstance Off
#Import __Main as Main

Critical()
SetTimer(CheckExit, -10)
if !Module.HasStarted(Main)
    throw Error("Main's body was not marked started")
Exit()
FileAppend("fail: Exit returned to the main body", "*")
ExitApp()

CheckExit() {
    FileAppend(Module.HasStarted(Main) ? "pass" : "fail: main body lost its started status", "*")
    ExitApp()
}
