#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#SingleInstance Off

#Module AHK
#Import AHK as Api

Critical()
SetTimer(CheckExit, -10)
if !Module.HasStarted(Api)
    throw Error("AHK's body was not marked started")
Exit()
FileAppend("fail: Exit returned to the AHK body", "*")
ExitApp()

CheckExit() {
    FileAppend(Module.HasStarted(Api) ? "pass" : "fail: AHK body lost its started status", "*")
    ExitApp()
}
