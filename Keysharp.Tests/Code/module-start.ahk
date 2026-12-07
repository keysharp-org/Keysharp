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
#Import FromMap

#Startup CheckBootstrap()
CheckBootstrap() {
    AssertEq(BootstrapRuns(), 0, A_LineNumber)
    AssertEq(Module.Import("Bootstrap"), Bootstrap, A_LineNumber)
    AssertEq(BootstrapRuns(), 0, A_LineNumber)
}

Log := ""
AssertEq(BootstrapRuns(), 0, A_LineNumber)
AssertEq(Bootstrap.Ran, 1, A_LineNumber)
AssertEq(BootstrapRuns(), 1, A_LineNumber)
Requested := Bootstrap
AssertEq(Log, "", A_LineNumber)
SetTitleMatchMode(1)
Held := SideEffects
AssertEq(Held, SideEffects, A_LineNumber)
AssertEq(A_TitleMatchMode, 1, A_LineNumber)
AssertEq(Log, "side,", A_LineNumber)
Requested := SideEffects
Requested := A_ThisModule
AssertEq(Log, "side,", A_LineNumber)

AssertEq(Module.Import("Prepared"), Prepared, A_LineNumber)
AssertEq(Log, "side,ctor,", A_LineNumber)
Requested := Prepared
AssertEq(Log, "side,ctor,", A_LineNumber)

Requested := CycleA
AssertEq(Log, "side,ctor,a1,b1,b2,a2,", A_LineNumber)
Requested := CycleB
AssertEq(Log, "side,ctor,a1,b1,b2,a2,", A_LineNumber)

Requested := Leaves
Requested := Leaves
AssertEq(Log, "side,ctor,a1,b1,b2,a2,exit,", A_LineNumber)

ErrorCount := 0
OnError(RecordFailure)
try {
    Requested := Faulty
} catch {
    Assert(false, A_LineNumber)
}
Requested := Faulty
OnError(RecordFailure, 0)
AssertEq(ErrorCount, 1, A_LineNumber)
AssertEq(Log, "side,ctor,a1,b1,b2,a2,exit,faulty,", A_LineNumber)

Requested := Builtins
Requested := Ks
AssertEq(Log, "side,ctor,a1,b1,b2,a2,exit,faulty,", A_LineNumber)
MapRuns := 0
CheckModuleValue()
FileAppend("pass", "*")

CheckModuleValue() {
    #Import Ks { A_Modules }
    for MappedModule, MappedName in A_Modules {
        if MappedName != "FromMap"
            continue
        AssertEq(MapRuns, 0, A_LineNumber)
        CapturedModule := MappedModule
        AssertEq(MapRuns, 1, A_LineNumber)
        AssertEq(CapturedModule.Ready, true, A_LineNumber)
        return
    }
    Assert(false, A_LineNumber)
}

BootstrapRuns(Increment := false) {
    static Count := 0
    if Increment
        Count += 1
    return Count
}

RecordFailure(Failure, Mode) {
    global ErrorCount
    AssertEq(Failure.Message, "start-failure", A_LineNumber)
    ErrorCount += 1
    return 1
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
Requested := A_ThisModule
Requested := CycleB
Main.Log .= "a2,"

#Module CycleB
#Import __Main as Main
#Import CycleA
Main.Log .= "b1,"
Requested := CycleA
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
#Import __Main { BootstrapRuns }
BootstrapRuns(true)
Ran := 1

#Module FromMap
#Import __Main as Main
Main.MapRuns += 1
Ready := true
