#NoTrayIcon
#ErrorStdOut
#Warn All, StdOut
#Warn StdOut

; =========================
; unit-graph.ahk
; Imported files compiled as separate units: a chain, an import cycle, a cycle of two Types.ahk files, an unused
; scoped import, named and wildcard re-exports, class bases across units, startup phases and library locations.
; =========================

#Include <assert>
#Import Ks { A_DefaultHotstringCaseSensitive }
#Import "unit_graph_log" { Add }
#Import "unit_graph_a" as A
#Import "unit_graph_a" { BNext, Relayed, ABox }
#Import "unit_graph_a" { Next as WildNext }
#Import "unit_graph_b" as B
#Import "unit_graph_b" { Money }
#Import "unit_graph_c" as C
#Import "unit_graph_left/Types.ahk" as LeftTypes
#Import GraphWild { Probe as WildProbe }
#Startup Add("startup-main,")
Add("auto-main,")

UnusedScope() {
    #Import "unit_graph_unused" as Unused
    return Unused
}

class MainBox extends ABox {
    Kind() => "main:" super.Kind()
}

; Re-exports resolve to B's one instance, whichever module names them.
AssertEq(BNext(), 1, A_LineNumber)
AssertEq(B.Next(), 2, A_LineNumber)
AssertEq(WildNext(), 3, A_LineNumber)
AssertEq(Relayed, 3, A_LineNumber)
AssertEq(B.Count, 3, A_LineNumber)

AssertEq(MainBox().Kind(), "main:a:base", A_LineNumber)
Assert(ABox.Prototype.Base == B.Base.Prototype, A_LineNumber)
Assert(MainBox() is B.Base, A_LineNumber)
AssertEq(C.FromD(), "d", A_LineNumber)
AssertEq(LeftTypes.OtherName(), "right", A_LineNumber)
AssertEq(LeftTypes.Name(), "left", A_LineNumber)

; Locations inside the library resolve to its own file and lines.
AssertEq(B.WhereLine(), 22, A_LineNumber)
Assert(InStr(B.WhereFile(), "unit_graph_b.ahk"), A_LineNumber)
AssertEq(B.DefaultLine(), 24, A_LineNumber)
AssertEq(B.UntilLine(), 27, A_LineNumber)
try {
    Money(1) + 0
    Assert(false, A_LineNumber)
} catch as Problem {
    AssertEq(Problem.Line, 18, A_LineNumber)
    Assert(InStr(Problem.File, "unit_graph_b.ahk"), A_LineNumber)
}
AssertEq((Money(1) + 2).Value, 3, A_LineNumber)

; A library's #Hotstring options are its own module's defaults, in its separately emitted unit.
Assert(B.CaseSensitiveDefault(), A_LineNumber)
Assert(!A_DefaultHotstringCaseSensitive, A_LineNumber)

; Every module's #Startup section runs, even one imported only by an unused function, before any module body.
Events := Add()
for Name in ["main", "a", "b", "c", "d", "unused"] {
    Assert(InStr(Events, "startup-" Name ","), A_LineNumber)
}
for Name in ["main", "a", "b", "c", "d"] {
    Assert(InStr(Events, "auto-" Name ","), A_LineNumber)
}
Assert(!InStr(Events, "auto-unused,"), A_LineNumber)
Requested := UnusedScope()
Assert(InStr(Add(), "auto-unused,"), A_LineNumber)
Assert(InStr(Events, "auto-") > InStr(Events, "startup-", , -1), A_LineNumber)

; Two other units' { * } imports supply Name: the later import's binds, in any case, and a declaration of the module's
; own comes before both.
AssertEq(WildProbe(), "d,d,own", A_LineNumber)
FileAppend "pass", "*"

#Module GraphWild
#Import "unit_graph_c" { * }
#Import "unit_graph_d" { * }
FromC() => "own"
Probe() => name() "," fromd() "," FROMC()
