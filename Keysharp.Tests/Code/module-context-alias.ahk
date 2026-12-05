#NoTrayIcon
#SingleInstance Off
#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#Import __Main as Main
#Import AHK as Builtins
#Import AHK { A_ThisModule as BuiltinModule }
#Import AliasValues
#Import AliasValues { Value as A_ThisModule }
#Import BuiltinContext
#Include <assert>

AssertEq(A_ThisModule, 42, A_LineNumber)
AssertEq(%"A_ThisModule"%, 42, A_LineNumber)
ModuleReference := &A_ThisModule
Assert(ModuleReference == AliasValues.__Ref("Value"), A_LineNumber)
A_ThisModule := 43
AssertEq(A_ThisModule, 43, A_LineNumber)
AssertEq(AliasValues.Value, 43, A_LineNumber)
%"A_ThisModule"% := 44
AssertEq(A_ThisModule, 44, A_LineNumber)
ModuleReference.__Value := 45
AssertEq(A_ThisModule, 45, A_LineNumber)
AssertEq(CheckScopedAlias(), 48, A_LineNumber)
AssertEq(AliasValues.Value, 48, A_LineNumber)
AssertEq(ModuleAliasRead(), 48, A_LineNumber)
AssertEq(AliasedDefault(), 48, A_LineNumber)
AssertEq(ParameterAlias(99), 99, A_LineNumber)
AssertEq(BuiltinModule, Main, A_LineNumber)
AssertEq(Builtins.A_ThisModule, Main, A_LineNumber)
AssertEq(BuiltinContext.ReadBuiltin(), BuiltinContext, A_LineNumber)
FileAppend "pass", "*"

CheckScopedAlias() {
    #Import AliasValues { Value as A_ThisModule }
    AssertEq(A_ThisModule, 45, A_LineNumber)
    AssertEq(%"A_ThisModule"%, 45, A_LineNumber)
    ScopedReference := &A_ThisModule
    Assert(ScopedReference == AliasValues.__Ref("Value"), A_LineNumber)
    A_ThisModule := 46
    AssertEq(A_ThisModule, 46, A_LineNumber)
    %"A_ThisModule"% := 47
    AssertEq(A_ThisModule, 47, A_LineNumber)
    ScopedReference.__Value := 48
    return A_ThisModule
}

AliasedDefault(Value := A_ThisModule) {
    #Import AliasValues { Value as A_ThisModule }
    return Value
}

ModuleAliasRead() => A_ThisModule
ParameterAlias(A_ThisModule) => A_ThisModule

#Module AliasValues
Value := 42

#Module BuiltinContext
#Import AHK { A_ThisModule }
ReadBuiltin() => A_ThisModule
