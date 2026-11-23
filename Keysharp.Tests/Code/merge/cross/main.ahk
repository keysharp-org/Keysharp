#Requires AutoHotkey v2.1-alpha.30
#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#Import "a" { Base, Pair, Point, Make, Fail, Id, Opt }
#Import "a" as A
#Import "b" as B
#Import "sub/a" as OtherA

class Derived extends Base {
    Kind() => "derived>" super.Kind()
    static Own := "main"
    class Inner extends Base.Nested {
    }
}
class Base2 {
    Kind() => "main's"
}
Say(parts*) {
    out := ""
    for part in parts
        out .= (A_Index > 1 ? " | " : "") part
    FileAppend(out "`n", "*")
}
d := Derived()
Say("kind", d.Kind(), d is Base, Type(d), Type(Derived.Inner()), Type(Base.Nested()), Derived.Own, Derived.Count)
Say("names", d.Kind.Name, Base.Prototype.Kind.Name, Make.Name, Base.Make.Name, A.Make.Name, Make()())
Say("same name", A.Base.Prototype.__Class, B.Base.Prototype.__Class, OtherA.Base.Prototype.__Class, B.Base().Kind(), OtherA.Base().Kind(), A.Base == B.Base)
Say("state", A.Bump(), A.Bump(), OtherA.Bump(), B.BumpA(), A.Counter)
Say("operators", (Pair(1, 2) + Pair(3, 4)).X, (B.Pair3() + Pair(10, 0)).X)
p := Point()
p.X := 7, p.Y := -3
Say("struct", p.X, p.Y, p.Ptr != 0, Type(p), Type(B.Boxed()), B.Boxed().P.X)
Say("params", Make.MinParams, Make.MaxParams, Fail.MinParams, Opt.MaxParams, Opt(1), Opt(1, 5), Id("id"))
name := "Kind"
Say("dynamic", d.%name%(), A.%"Id"%(4), HasMethod(d, "Kind"), HasMethod(d, "Missing"))
try Fail("boom")
catch as e
    Say("error", Type(e), e.Message, e.What, SubStr(e.File, InStr(e.File, "\",, -1) + 1), e.Line)
try B.DeepFail()
catch as e
    Say("custom", Type(e), e.Message, e is Error, e.What, SubStr(e.File, InStr(e.File, "\",, -1) + 1), e.Line)
try d.Missing()
catch as e
    Say("missing", Type(e), e.Message)
try B.Base().Missing()
catch as e
    Say("missing imported", Type(e), e.Message)
try Make(1, 2, 3)
catch as e
    Say("count", Type(e), e.Message, e.Extra)
Say("where", SubStr(A.File(), InStr(A.File(), "\",, -1) + 1), A.Line(), B.Cycle(), A.Closure(3)(4), B.Switched(2), B.Switched("x"))
props := ""
for prop in Base.Prototype.OwnProps()
    props .= prop ","
Say("props", props)
Say("base of", Derived.Base == Base, Derived.Inner.Base.Prototype.__Class, A.Log())