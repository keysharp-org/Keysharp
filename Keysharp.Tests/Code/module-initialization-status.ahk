#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#SingleInstance Off
#Include <assert>
#Import Worker
#Import ExitWorker
#Import AHK as GlobalApi

#Startup CheckPending()
CheckPending() {
    AssertEq(BodyLog(), "", A_LineNumber)
}

AssertEq(BodyLog(), "AHK,", A_LineNumber)
BodyLog("main,")
AssertEq(Worker.Ran, 1, A_LineNumber)
AssertEq(BodyLog(), "AHK,main,worker,", A_LineNumber)
AssertEq(ExitWorker.Ran, 1, A_LineNumber)
Requested := Worker
Requested := ExitWorker
Requested := GlobalApi
AssertEq(BodyLog(), "AHK,main,worker,exit,", A_LineNumber)
FileAppend("pass", "*")

BodyLog(Value := "") {
    static Log := ""
    Log .= Value
    return Log
}

#Module Worker
#Import __Main { BodyLog }
BodyLog("worker,")
Ran := 1

#Module ExitWorker
#Import __Main { BodyLog }
BodyLog("exit,")
Ran := 1
Exit()

#Module AHK
#Import __Main { BodyLog }
BodyLog("AHK,")
