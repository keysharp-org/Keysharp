#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#Include <assert>
#Import __Main as Main
#Import Worker
#Import ExitWorker
#Import AHK as GlobalApi
#Import Ks

#Startup CheckPending()
CheckPending() {
    AssertEq(Module.HasStarted(Main), false, A_LineNumber)
    AssertEq(Module.HasStarted(Worker), false, A_LineNumber)
    AssertEq(Module.HasStarted(ExitWorker), false, A_LineNumber)
    AssertEq(Module.HasStarted(GlobalApi), false, A_LineNumber)
    AssertEq(Module.HasStarted(Ks), true, A_LineNumber)
}

AssertEq(Module.HasStarted(Main), true, A_LineNumber)
; A module starts at its first use, and asking about it is no use.
AssertEq(Module.HasStarted(Worker), false, A_LineNumber)
AssertEq(Worker.Ran, 1, A_LineNumber)
AssertEq(Module.HasStarted(Worker), true, A_LineNumber)
AssertEq(ExitWorker.Ran, 1, A_LineNumber)
AssertEq(Module.HasStarted(ExitWorker), true, A_LineNumber)
AssertEq(Module.HasStarted(GlobalApi), true, A_LineNumber)
Throws(() => Module.HasStarted(42), A_LineNumber, TypeError)
Throws(() => Module.HasStarted({}), A_LineNumber, TypeError)
ErrorCount := 0
OnError(ContinueStatusError)
Result := Module.HasStarted("Worker")
OnError(ContinueStatusError, 0)
AssertEq(ErrorCount, 1, A_LineNumber)
AssertEq(Result, "", A_LineNumber)
FileAppend("pass", "*")

ContinueStatusError(Failure, Mode) {
    global ErrorCount
    Assert(Failure is TypeError, A_LineNumber)
    ErrorCount += 1
    return -1
}

#Module Worker
#Import Worker as Self
Ran := 1
if !Module.HasStarted(Self)
    throw Error("Worker's body was not marked started")

#Module ExitWorker
#Import ExitWorker as Self
Ran := 1
if !Module.HasStarted(Self)
    throw Error("ExitWorker's body was not marked started")
Exit()

#Module AHK
#Import AHK as Self
if !Module.HasStarted(Self)
    throw Error("AHK's body was not marked started")
