#NoTrayIcon
#ErrorStdOut
#Warn All, StdOut
#Import Ks { A_DefaultHotstringCaseSensitive, A_DefaultHotstringDetectWhenInsideWord }
#Import Ks { A_DefaultHotstringDoBackspace, A_DefaultHotstringOmitEndChar }
#Import Ks { A_DefaultHotstringNoMouse, A_DefaultHotstringEndChars }
#Import Ks { A_DefaultHotstringEndCharRequired, A_MaxThreadsPerHotkey }
#Import Recorder
#Import First
#Import Second

#Startup Recorder.Started("main")
#Startup Hotstring("?")
#Hotstring C0
#Hotstring *
#HotIf false
^!+F13::return

Recorder.BeginAuto("main")
Recorder.Check(!A_DefaultHotstringCaseSensitive && A_DefaultHotstringDetectWhenInsideWord, "main defaults")
Recorder.Check(A_DefaultHotstringDoBackspace && !A_DefaultHotstringOmitEndChar, "main isolation")
Recorder.Check(A_DefaultHotstringNoMouse && A_DefaultHotstringEndChars == 'xy"', "global recognizer")
Recorder.Check(First.Defaults() && Second.Defaults(), "calls use owning module")
Recorder.Check(A_MaxThreadsPerHotkey == 1 && First.MaxThreads() == 5, "A_MaxThreadsPerHotkey is per module")
Recorder.Check(Condition("^!+F13") == "set", "#HotIf applies")
Recorder.Check(Condition("^!+F14") == "none", "#Module reopening does not take the previous module's #HotIf")
Recorder.Check(Condition("^!+F15") == "set", "#Module reopening resumes the module's own #HotIf")
; A module reopened by Module.Import takes neither its own condition nor the importing thread's.
HotIf(ImporterCondition)
try
    Module.Import("Lib/module_hotif_reopen_target")
catch Any as ImportFailure
    Recorder.Check(false, "run-time import: " . ImportFailure.Message)
Recorder.Check(Condition("^!+F16") == "none", "Module.Import reopening starts without a condition")
Recorder.Check(Condition("^!+F17") == "set", "#HotIf applies in a section Module.Import reopens")
Recorder.Check(Condition("^!+F18") == "set", "#Module reopening within an import resumes that import's #HotIf")
Recorder.EndAuto()
ExitApp() ; the hotkeys would keep the script running

; Hotkey finds only the variant of the current condition, so with none it tells whether a hotkey was declared with one.
Condition(Key) {
    HotIf()
    try {
        Hotkey(Key, , "Off")
        return "none"
    } catch TargetError as Failure
        return InStr(Failure.Message, "variant") ? "set" : Failure.Message
}

ImporterCondition(Key) => false

Defaults() => !A_DefaultHotstringCaseSensitive && A_DefaultHotstringDetectWhenInsideWord
    && !A_DefaultHotstringEndCharRequired

DeclarationsPending() => A_DefaultHotstringEndCharRequired

#Module First
#Import Ks { A_DefaultHotstringCaseSensitive, A_DefaultHotstringDetectWhenInsideWord }
#Import Ks { A_DefaultHotstringDoBackspace, A_DefaultHotstringOmitEndChar, A_MaxThreadsPerHotkey }
#Import Recorder

#Startup Recorder.Started("first")
#Startup Hotstring("C")
#Hotstring O
#Hotstring NoMouse

Recorder.BeginAuto("first")
Recorder.Check(Defaults(), "first defaults survive startup and reopening")
A_MaxThreadsPerHotkey := 5
Recorder.EndAuto()

MaxThreads() => A_MaxThreadsPerHotkey

Defaults() => A_DefaultHotstringCaseSensitive && !A_DefaultHotstringDetectWhenInsideWord
    && !A_DefaultHotstringDoBackspace && A_DefaultHotstringOmitEndChar

DeclarationsPending() => A_DefaultHotstringDoBackspace

#Module Second
#Import Ks { A_DefaultHotstringCaseSensitive, A_DefaultHotstringDetectWhenInsideWord }
#Import Ks { A_DefaultHotstringDoBackspace, A_DefaultHotstringOmitEndChar }
#Import Recorder

#Startup Recorder.Started("second")
; Quote marks around options are dropped, while, as in AutoHotkey, those around EndChars stay in the argument.
#Hotstring "C"
#Hotstring "EndChars xy"
#HotIf false

Recorder.BeginAuto("second")
Recorder.Check(Defaults(), "second defaults")
Recorder.EndAuto()

Defaults() => A_DefaultHotstringCaseSensitive && !A_DefaultHotstringDetectWhenInsideWord
    && A_DefaultHotstringDoBackspace && !A_DefaultHotstringOmitEndChar

DeclarationsPending() => !A_DefaultHotstringCaseSensitive

#Module First
#Hotstring B0
^!+F14::return

#Module __Main
^!+F15::return

#Module Recorder
#Import __Main as Main
#Import First
#Import Second
Started(Name?) {
    static Names := []
    if IsSet(Name) {
        Check(Main.DeclarationsPending() && First.DeclarationsPending() && Second.DeclarationsPending(), "Startup before declarations for " . Name)
        Names.Push(Name)
    }
    return Names.Length
}

BeginAuto(Name) {
    Check(Started() == 3, "all Startup sections before " . Name)
    Check(Main.Defaults() && First.Defaults() && Second.Defaults(), "all declarations before " . Name)
}

EndAuto() {
    static AutoCount := 0
    AutoCount += 1
    if AutoCount == 3
        FileAppend("pass", "*")
}

Check(Condition, Tag) {
    if !Condition
        FileAppend("fail " . Tag . "`n", "*")
}
