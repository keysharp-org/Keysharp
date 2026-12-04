#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#SingleInstance Off
#Import Broken
#Import Prepared
#Startup OnError(RecordConstructorFailure)

BodyCount := 0
ErrorCount := 0
Module.Start(Prepared)
if Prepared.Value != "ready"
    throw Error("A successful early return skipped the module body")
Critical()
SetTimer(CheckFailure, -10)
Module.Start(Broken)

RecordConstructorFailure(Failure, Mode) {
    global ErrorCount
    if Failure.Message != "ctor-failed"
        FileAppend("fail: unexpected constructor error", "*")
    ErrorCount += 1
    return 1
}

CheckFailure() {
    global BodyCount, ErrorCount
    FileAppend(BodyCount == 0 && ErrorCount == 1 && !Module.HasStarted(Broken)
        ? "pass" : "fail: a failed type initializer ran the module body", "*")
    ExitApp()
}

#Module Broken
#Import __Main as Main
Main.BodyCount += 1
#CSharp
static Broken() { throw new System.InvalidOperationException("ctor-failed"); }
#EndCSharp

#Module Prepared
Value := ReadMarker()
#CSharp
public static readonly object Marker;
static Prepared() {
    SetMarker(ref Marker);
    if ((string)Marker == "ready") return;
}
private static void SetMarker(ref object marker) => marker = "ready";
public static object ReadMarker() => Marker;
#EndCSharp
