#ErrorStdOut
#Warn All, StdOut
#Warn StdOut
#NoTrayIcon
#Include <assert>
#Import RefFirst
#Import RefFirst { a as firstA }
#Import RefSecond

; What may stand in for a variable reference, and what a reference does when read or written through.
; A VarRef always works; so does any object declaring __Value ("virtual reference"). Anything else handed to
; an output parameter is an error rather than an object that quietly grows a __Value nothing reads.

class VRef {
	v := "initial"
	__Value {
		get => this.v
		set => this.v := value
	}
}

; --- 1. A real VarRef reaches every parameter that takes one -------------------
s := "hello"
AssertEq(StrGet(StrPtr(&s)), "hello", A_LineNumber)   ; not the ref's own text form

t := "abc"
capacityError := false
try VarSetStrCapacity(&t, 0x80000000)
catch MemoryError
	capacityError := true
Assert(capacityError && t = "abc", A_LineNumber)
AssertEq(VarSetStrCapacity(&t, 100), 100, A_LineNumber)

f := ""
SplitPath("C:/a/b.txt", &f)
AssertEq(f, "b.txt", A_LineNumber)

; --- 2. ... and so does a virtual reference -----------------------------------
vr := VRef()
SplitPath("C:/a/b.txt", vr)
AssertEq(vr.__Value, "b.txt", A_LineNumber)
Throws(() => VarSetStrCapacity(VRef(), 100), A_LineNumber, TypeError)  ; only a variable has memory to size, as in AutoHotkey

; --- 3. Anything else is a TypeError, not a silently absorbed output ----------
Throws(() => SplitPath("C:/a/b.txt", Map()), A_LineNumber, TypeError)
Throws(() => SplitPath("C:/a/b.txt", [1, 2]), A_LineNumber, TypeError)
Throws(() => SplitPath("C:/a/b.txt", "notaref"), A_LineNumber, TypeError)
Throws(() => VarSetStrCapacity(Map(), 100), A_LineNumber, TypeError)

m := Map()
try SplitPath("C:/a/b.txt", m)
Assert(!m.HasOwnProp("__Value"), A_LineNumber)        ; the failed write defined nothing

; --- 4. A user function's &param holds to the same rule -----------------------
Fill(&p)
{
	p := "written"
}

q := ""
Fill(&q)
AssertEq(q, "written", A_LineNumber)

v2 := VRef()
Fill(v2)
AssertEq(v2.__Value, "written", A_LineNumber)

Throws(() => Fill(5), A_LineNumber, TypeError)
Throws(() => Fill(Map()), A_LineNumber, TypeError)

Ignore(&p) => 1
Throws(() => Ignore(5), A_LineNumber, TypeError)

m2 := Map()
try Fill(m2)
Assert(!m2.HasOwnProp("__Value"), A_LineNumber)

class InheritedRef {}
InheritedRef.Prototype.DefineProp("__Value", {Value: "original"})
inherited := InheritedRef()
Throws(() => Fill(inherited), A_LineNumber, PropertyError)
Assert(!inherited.HasOwnProp("__Value"), A_LineNumber)
AssertEq(inherited.__Value, "original", A_LineNumber)

FillDynamic(&slot) {
	name := "slot"
	%name% := "written"
}
Throws(() => FillDynamic(inherited), A_LineNumber, PropertyError)
Assert(!inherited.HasOwnProp("__Value"), A_LineNumber)

; Compound assignment and ++ through a &param go through the same write.
Bump(&n)
{
	n += 5
	n++
	return n
}

k := 1
AssertEq(Bump(&k), 7, A_LineNumber)
AssertEq(k, 7, A_LineNumber)

; --- 5. IsSetRef wants an actual reference -----------------------------------
AssertEq(IsSetRef(&neverSet), 0, A_LineNumber)
set := 1
AssertEq(IsSetRef(&set), 1, A_LineNumber)
Throws(() => IsSetRef(Map()), A_LineNumber, TypeError)
Throws(() => IsSetRef("a string"), A_LineNumber, TypeError)
Throws(() => IsSetRef(VRef()), A_LineNumber, TypeError)   ; implements __Value, but is not a reference

; --- 6. A VarRef is not an Object, so it owns no properties --------------------
u := "original"
ru := &u
Throws(() => DefineProp(ru, "__Value", {Get: (this) => "redefined"}), A_LineNumber, ValueError)
Throws(() => ({}.DefineProp)(ru, "__Value", {Get: (this) => "redefined"}), A_LineNumber, TypeError)
Throws(() => ObjOwnProps(ru), A_LineNumber, TypeError)
AssertEq(ru.__Value, "original", A_LineNumber)

; --- 7. A PropRef is a reference wherever a VarRef is -------------------------
class Holder {
	p := "orig"
}
h := Holder()
SplitPath("C:/a/b.txt", &h.p)
AssertEq(h.p, "b.txt", A_LineNumber)

; --- 8. A variable has one reference --------------------------------------------
Assert(&k == &k, A_LineNumber)
refName := "k"
Assert(&%refName% == &k, A_LineNumber)

; So does a function's local, one a nested function captures, and a static.
LocalIdentity() {
	static kept := ""
	own := 1
	Inner() => &own
	return (&own == &own) . (Inner() == &own) . (&kept == &kept)
}
AssertEq(LocalIdentity(), "111", A_LineNumber)

; Functions importing different variables under one alias each reach their own.
FillFirst() {
	#Import RefFirst { a as x }
	Fill(&x)
}
FillFirst()
AssertEq(RefFirst.a, "written", A_LineNumber)
AssertEq(RefSecond.b, "b0", A_LineNumber)
SecondRef() {
	#Import RefSecond { b as x }
	return &x
}
secondB := SecondRef()
Assert(secondB != &firstA, A_LineNumber)
Fill(secondB)
AssertEq(RefSecond.b, "written", A_LineNumber)

; A name C# reserves still has one reference.
out := "x"
Assert(&out == &%"out"%, A_LineNumber)

; The room a module gives its variable is the room an importer sees.
ImportedCapacity() {
	#Import RefFirst { a as shared }
	return VarSetStrCapacity(&shared)
}
AssertEq(RefFirst.Reserve(), 260, A_LineNumber)
AssertEq(ImportedCapacity(), 260, A_LineNumber)
Assert(&firstA == RefFirst.ARef(), A_LineNumber)

FileAppend "pass", "*"

#Module RefFirst
a := "a0"
Reserve() {
	global a
	return VarSetStrCapacity(&a, 260)
}
ARef() {
	global a
	return &a
}

#Module RefSecond
b := "b0"
