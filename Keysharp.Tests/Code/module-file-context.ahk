#NoTrayIcon
#SingleInstance Off
#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#Import "module-file-context/First.ahk" as First
#Import "module-file-context/Second.ahk" as Second
#Import "module-file-context/First.ahk:X" as FirstX
#Import "module-file-context/Second.ahk:X" as SecondX
#Import __Main as Main
#Import AHK as Builtins
#Include <assert>

Check(Main.FirstContext(), First, FirstX, Main)
Check(Builtins.FirstAhkContext(), First, FirstX, Builtins)
Check(Main.SecondContext(), Second, SecondX, Main)
Check(Builtins.SecondAhkContext(), Second, SecondX, Builtins)
AssertEq(Main.FirstFromMain, First, A_LineNumber)
AssertEq(Main.FirstXFromMain, FirstX, A_LineNumber)
AssertEq(Builtins.FirstFromAhk, First, A_LineNumber)
AssertEq(Builtins.SecondFromAhk, Second, A_LineNumber)
AssertEq(Builtins.SecondXFromAhk, SecondX, A_LineNumber)
AssertEq(Main.SecondFromMain, Second, A_LineNumber)
AssertEq(First.AfterInit(), First, A_LineNumber)
AssertEq(Second.AfterInit(), Second, A_LineNumber)
AssertEq(FirstX.Value, "first", A_LineNumber)
AssertEq(SecondX.Value, "second", A_LineNumber)
FileAppend "pass", "*"

Check(Identity, Root, Submodule, Logical) {
    AssertEq(Identity[1], Root, A_LineNumber)
    AssertEq(Identity[2], Root, A_LineNumber)
    AssertEq(Identity[3], Root, A_LineNumber)
    AssertEq(Identity[4], Submodule, A_LineNumber)
    AssertEq(Identity[5], Submodule, A_LineNumber)
    AssertEq(Identity[6], Logical, A_LineNumber)
    AssertEq(Identity[7].Value, 7, A_LineNumber)
}

#Module X
Value := "main"
