#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#SingleInstance Off
#Include <assert>
#Import __Main as Main
#Import AHK as Builtins
#Import Ks
#Import SideEffects
#Import UnusedDependency
#Import Prepared
#Import CycleA
#Import CycleB
#Import Leaves
#Import Faulty
#Import Bootstrap
#Import ReturnMode

#Startup CheckBootstrap()
CheckBootstrap() {
    AssertEq(Module.HasStarted(Bootstrap), false, A_LineNumber)
    Module.Start(Bootstrap)
    AssertEq(Module.HasStarted(Bootstrap), false, A_LineNumber)
}

Log := ""
AssertEq(Module.HasStarted(Bootstrap), true, A_LineNumber)
AssertEq(Bootstrap.Ran, 1, A_LineNumber)
Module.Start(Bootstrap)

Held := Module.Import("SideEffects")
AssertEq(Held, SideEffects, A_LineNumber)
AssertEq(Module.HasStarted(Held), false, A_LineNumber)
SetTitleMatchMode(1)
AssertEq(Module.Start(Held), "", A_LineNumber)
AssertEq(Module.HasStarted(Held), true, A_LineNumber)
AssertEq(A_TitleMatchMode, 1, A_LineNumber)
AssertEq(Log, "side,", A_LineNumber)
Module.Start(SideEffects)
Module.Start(A_ThisModule)
AssertEq(Log, "side,", A_LineNumber)
AssertEq(Module.HasStarted(UnusedDependency), false, A_LineNumber)

AssertEq(Module.HasStarted(Prepared), false, A_LineNumber)
Module.Start(Prepared)
AssertEq(Log, "side,ctor,", A_LineNumber)
Module.Start(Prepared)
AssertEq(Log, "side,ctor,", A_LineNumber)

Module.Start(CycleA)
AssertEq(Module.HasStarted(CycleA), true, A_LineNumber)
AssertEq(Module.HasStarted(CycleB), true, A_LineNumber)
AssertEq(Log, "side,ctor,a1,b1,b2,a2,", A_LineNumber)
Module.Start(CycleB)
AssertEq(Log, "side,ctor,a1,b1,b2,a2,", A_LineNumber)

Module.Start(Leaves)
AssertEq(Module.HasStarted(Leaves), true, A_LineNumber)
Module.Start(Leaves)
AssertEq(Log, "side,ctor,a1,b1,b2,a2,exit,", A_LineNumber)

ErrorCount := 0
OnError(RecordFailure)
try {
    Module.Start(Faulty)
} catch {
    Assert(false, A_LineNumber)
}
AssertEq(Module.HasStarted(Faulty), true, A_LineNumber)
Module.Start(Faulty)
OnError(RecordFailure, 0)
AssertEq(ErrorCount, 1, A_LineNumber)
AssertEq(Log, "side,ctor,a1,b1,b2,a2,exit,faulty,", A_LineNumber)

Throws(() => Module.Start(42), A_LineNumber, TypeError)
Throws(() => Module.Start({}), A_LineNumber, TypeError)
ErrorCount := 0
OnError(ContinueTypeError)
Result := Module.Start("SideEffects")
OnError(ContinueTypeError, 0)
AssertEq(ErrorCount, 1, A_LineNumber)
AssertEq(Result, "", A_LineNumber)
Module.Start(Builtins)
Module.Start(Ks)
Assert(ReturnMode.StartReturnsUnset(), A_LineNumber)
AssertEq(Log, "side,ctor,a1,b1,b2,a2,exit,faulty,", A_LineNumber)
AssertEq(Module.HasStarted(UnusedDependency), false, A_LineNumber)
FileAppend("pass", "*")

RecordFailure(Failure, Mode) {
    global ErrorCount
    AssertEq(Failure.Message, "start-failure", A_LineNumber)
    ErrorCount += 1
    return 1
}

ContinueTypeError(Failure, Mode) {
    global ErrorCount
    Assert(Failure is TypeError, A_LineNumber)
    ErrorCount += 1
    return -1
}

#Module SideEffects
#Import __Main as Main
#Import UnusedDependency
Main.Log .= "side,"
SetTitleMatchMode("RegEx")

#Module UnusedDependency
throw Error("An unused dependency started")

#Module Prepared
#Import __Main as Main
Main.Log .= ReadMarker() ","
#CSharp
static string marker;
static Prepared() { marker = "ctor"; }
public static object ReadMarker() => marker;
#EndCSharp

#Module CycleA
#Import __Main as Main
#Import CycleB
Main.Log .= "a1,"
Module.Start(A_ThisModule)
Module.Start(CycleB)
Main.Log .= "a2,"

#Module CycleB
#Import __Main as Main
#Import CycleA
Main.Log .= "b1,"
Module.Start(CycleA)
Main.Log .= "b2,"

#Module Leaves
#Import __Main as Main
Main.Log .= "exit,"
Exit()

#Module Faulty
#Import __Main as Main
Main.Log .= "faulty,"
throw Error("start-failure")

#Module Bootstrap
Ran := 1

#Module ReturnMode
#Requires AutoHotkey v2.1-alpha
StartReturnsUnset() {
    Result := (Module.Start(A_ThisModule)?)
    return !IsSet(Result)
}
