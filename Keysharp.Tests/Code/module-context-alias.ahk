#NoTrayIcon
#SingleInstance Off
#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#Import __Main as Main
#Import AHK as Builtins
#Import AHK { A_FileModule as BuiltinFileModule }
#Import AliasValues
#Import AliasValues { Value as A_FileModule }
#Import BuiltinContext
#Import "module-context-alias/Defaults.ahk" as Defaults
#Include <assert>

AssertEq(A_FileModule, 42, A_LineNumber)
AssertEq(%"A_FileModule"%, 42, A_LineNumber)
ModuleReference := &A_FileModule
Assert(ModuleReference == AliasValues.__Ref("Value"), A_LineNumber)
A_FileModule := 43
AssertEq(A_FileModule, 43, A_LineNumber)
AssertEq(AliasValues.Value, 43, A_LineNumber)
%"A_FileModule"% := 44
AssertEq(A_FileModule, 44, A_LineNumber)
ModuleReference.__Value := 45
AssertEq(A_FileModule, 45, A_LineNumber)
AssertEq(CheckScopedAlias(), 48, A_LineNumber)
AssertEq(AliasValues.Value, 48, A_LineNumber)
AssertEq(ModuleAliasRead(), 48, A_LineNumber)
AssertEq(AliasedDefault(), 48, A_LineNumber)
AssertEq(ParameterAlias(99), 99, A_LineNumber)
AssertEq(BuiltinFileModule, Main, A_LineNumber)
AssertEq(Builtins.A_FileModule, Main, A_LineNumber)
AssertEq(BuiltinContext.ReadBuiltin(), Main, A_LineNumber)
AssertEq(BuiltinContext.ReadExecutionAlias(), BuiltinContext, A_LineNumber)
AssertEq(Defaults.RootDefault(), Defaults, A_LineNumber)
AssertEq(Main.FileModuleBuiltinDefault(), Defaults, A_LineNumber)
FileAppend "pass", "*"

CheckScopedAlias() {
    #Import AliasValues { Value as A_FileModule }
    AssertEq(A_FileModule, 45, A_LineNumber)
    AssertEq(%"A_FileModule"%, 45, A_LineNumber)
    ScopedReference := &A_FileModule
    Assert(ScopedReference == AliasValues.__Ref("Value"), A_LineNumber)
    A_FileModule := 46
    AssertEq(A_FileModule, 46, A_LineNumber)
    %"A_FileModule"% := 47
    AssertEq(A_FileModule, 47, A_LineNumber)
    ScopedReference.__Value := 48
    return A_FileModule
}

AliasedDefault(Value := A_FileModule) {
    #Import AliasValues { Value as A_FileModule }
    return Value
}

ModuleAliasRead() => A_FileModule
ParameterAlias(A_FileModule) => A_FileModule

#Module AliasValues
Value := 42

#Module BuiltinContext
#Import AHK { A_FileModule }
ReadBuiltin() => A_FileModule
ReadExecutionAlias() {
    #Import AHK { A_ThisModule as A_FileModule }
    return A_FileModule
}
