#NoTrayIcon
#ErrorStdOut
#Warn All, StdOut
#Warn StdOut

; =========================
; module-export.ahk
; Implicit exports, module-object imports, wildcard filtering and quoted import behavior
; =========================

#import D as DModule
#import "D" { Named as DNamed, _Private as ExplicitPrivate }
#import "D" { * }
#import E
#import V as ModV
#import "Bridge" { * }
#import "Bridge" { LocalFn as ExplicitLocal }
#import "AliasRelay" { * }
#import "KindRelay" { Shared as LiveShared }
#import VariableSource
#import "VariableBridge" { Bridged as TopBridged }
#import RelaySource
#import Export { Literal as LiteralExport }
#import Export:Inner as ExportInner
#Import CreatedSource { Missing as CreatedAlias }
#Import CreatedSource
#Import CreatedConsumer
#Import IndirectRelay { Shared as IndirectAlias }
#Import IndirectConsumer
#Import DuplicateFlagsConsumer
#Import CoarseWildcardConsumer
#Import DemandedWildcardRelay { Shared as DemandedShared }
#Import DemandedWildcardConsumer
#Import CycleA { X as CycleAX }
#Import CycleB { X as CycleBX }
#Import CycleC { X as CycleCX }
#Import AHK { StrLen as SeededLength, MissingAhkExport }
#Import BuiltinRelay { StrLen as ForwardedLength }
#Import NestedOwner
#Import NestedOwner { * }

; quoted module import should not add module name unless alias is given
#import "Q"
#Include <assert>

; ---- aliases and bare imports bind module objects, never a same-named/default declaration
AssertEq(DModule.DefaultFunc(), 123, A_LineNumber)
AssertEq(E.ExplicitDefaultBare(), 321, A_LineNumber)

; ---- direct globals are exported without an Export declaration
AssertEq(DNamed(), 5, A_LineNumber)
AssertEq(DefaultFunc(), 123, A_LineNumber)
AssertEq(Named(), 5, A_LineNumber)

; ---- only #Import Export forwards imported names to wildcard consumers
AssertEq(ReFn(), 5, A_LineNumber)
AssertEq(ExportValue, "ordinary identifier", A_LineNumber)
AssertEq(ExplicitDefaultBare(), 321, A_LineNumber)
Assert(!IsSet(LocalFn), A_LineNumber)
AssertEq(ExplicitLocal(), 5, A_LineNumber)

; ---- a name a module binds only through an import of its own is what that import binds, a variable included
RelayedCounter() {
	#import "VariableBridge" { Bridged }
	Bridged += 1
	return RelaySource.Counter
}
AssertEq(RelayedCounter(), 2, A_LineNumber)
AssertEq(TopBridged, 2, A_LineNumber)
TopBridged := 3
AssertEq(RelaySource.Counter, 3, A_LineNumber)

AssertEq(ForwardedAlias(), 5, A_LineNumber)
Assert(!IsSet(_RePrivate), A_LineNumber)

; ---- a re-export resolved through competing wildcards keeps its variable kind and write-through behavior
AssertEq(LiveShared, 1, A_LineNumber)
LiveShared := 2
AssertEq(VariableSource.Shared, 2, A_LineNumber)
AssertEq(IndirectAlias, 2, A_LineNumber)
Assert(!IndirectConsumer.DynamicIsSet("Shared"), A_LineNumber)
Assert(DuplicateFlagsConsumer.DynamicIsSet("Exported"), A_LineNumber)
Assert(!DuplicateFlagsConsumer.DynamicIsSet("Shared"), A_LineNumber)
AssertEq(CoarseWildcardConsumer.Dynamic("Shared"), 2, A_LineNumber)
Assert(CoarseWildcardConsumer.Dynamic("Named") == DNamed, A_LineNumber)
AssertEq(DemandedShared, 2, A_LineNumber)
Assert(!DemandedWildcardConsumer.DynamicIsSet("Shared"), A_LineNumber)
Assert(!IsSet(CycleAX) && !IsSet(CycleBX) && !IsSet(CycleCX), A_LineNumber)
CycleAX := "cycle storage"
AssertEq(CycleBX, "cycle storage", A_LineNumber)
AssertEq(CycleCX, "cycle storage", A_LineNumber)
Assert(!IsSet(MissingAhkExport), A_LineNumber)
Assert(ForwardedLength == SeededLength, A_LineNumber)
AssertEq(ForwardedLength("abc"), 3, A_LineNumber)

; ---- a nested module reaches a wildcard consumer only through #Import Export, though its parent has both as members
AssertEq(Type(ExportedChild), "Module", A_LineNumber)
AssertEq(ExportedChild.Value, "exported", A_LineNumber)
Assert(!IsSet(UnexportedChild), A_LineNumber)
AssertEq(NestedOwner.UnexportedChild.Value, "unexported", A_LineNumber)

; ---- Export can be a literal module name when no second module specifier follows it
AssertEq(LiteralExport(), "literal Export module", A_LineNumber)
AssertEq(Export.Literal(), "literal Export module", A_LineNumber)
AssertEq(ExportInner.Value, "nested in Export", A_LineNumber)

; A named import creates an unset source variable before wildcard re-exports are bound.
Assert(!IsSet(CreatedAlias), A_LineNumber)
CreatedAlias := "created"
AssertEq(CreatedConsumer.Dynamic("Missing"), "created", A_LineNumber)
Assert(CreatedConsumer.__Ref("Missing") == CreatedSource.__Ref("Missing"), A_LineNumber)

; ---- wildcard import excludes private-style underscore names, while explicit import permits them
Assert(!IsSet(_Private), A_LineNumber)
AssertEq(ExplicitPrivate(), "private", A_LineNumber)

; ---- importing via "from D" should NOT add D unless aliased
a := IsSet(D)
AssertEq(a, false, A_LineNumber)

; ---- quoted import "Q" should NOT add Q to namespace
a := IsSet(Q)
AssertEq(a, false, A_LineNumber)

; ---- module variables can be assigned through a module object
a := ModV.Var
AssertEq(a, 1, A_LineNumber)

ModV.Var := 7
a := ModV.Var
AssertEq(a, 7, A_LineNumber)


FileAppend "pass", "*"

#Module D
DefaultFunc() => 123
Named() => 5
_Private() => "private"
export := "ordinary identifier"

#Module E
ExplicitDefaultBare() => 321
E() => "same-name declarations are ordinary members"
_RePrivate() => "private"

#Module V
Var := 1

#Module Q
; empty on purpose

#Module Bridge
#Import "D" { Named as LocalFn }
#Import Export "D" { Named as ReFn, export as ExportValue }
#Import Export "E" { * }

#Module AliasRelay
#Import Export Bridge { LocalFn as ForwardedAlias }

#Module FunctionSource
Shared() => "function"

#Module VariableSource
Shared := 1

#Module WildAlias
#Import "FunctionSource" { * }
#Import "VariableSource" { * }

#Module RelaySource
Counter := 1

#Module VariableBridge
#Import RelaySource { Counter as Bridged }

#Module KindRelay
#Import Export WildAlias { Shared }

#Module Export
Literal() => "literal Export module"

#Module CreatedConsumer
#Import CreatedRelay { * }
Dynamic(Name) => %Name%

#Module CreatedRelay
#Import Export CreatedSource { * }

#Module CreatedSource

#Module IndirectRelay
#Import VariableSource { * }

#Module IndirectConsumer
#Import IndirectRelay { * }
DynamicIsSet(Name) => IsSet(%Name%)

#Module DuplicateFlagsRelay
#Import VariableSource { Shared as Exported }
#Import Export VariableSource { Shared as Exported }
#Import Export VariableSource { Shared }
#Import VariableSource { Shared }
#Import Export FunctionSource { * }
#Import VariableSource { * }

#Module DuplicateFlagsConsumer
#Import DuplicateFlagsRelay { * }
DynamicIsSet(Name) => IsSet(%Name%)

#Module CoarseWildcardRelay
#Import Export FunctionSource { * }
#Import VariableSource { * }
#Import D { * }

#Module CoarseWildcardConsumer
#Import CoarseWildcardRelay { * }
Dynamic(Name) => %Name%

#Module DemandedWildcardRelay
#Import Export FunctionSource { * }
#Import VariableSource { * }

#Module DemandedWildcardConsumer
#Import DemandedWildcardRelay { * }
DynamicIsSet(Name) => IsSet(%Name%)

#Module CycleA
#Import CycleB { * }

#Module CycleB
#Import CycleC { * }

#Module CycleC
#Import CycleA { * }

#Module BuiltinRelay
#Import Export AHK { * }

#Module NestedOwner
#Import Export NestedOwner:ExportedChild
#Import NestedOwner:UnexportedChild

#Module NestedOwner:ExportedChild
Value := "exported"

#Module NestedOwner:UnexportedChild
Value := "unexported"

#Module Export:Inner
Value := "nested in Export"
