#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#Include <assert>

obj := { a: 1, b: 2 }

cap0 := ObjGetCapacity(obj)
Assert(cap0 >= 2, A_LineNumber)

cap1 := ObjSetCapacity(obj, 64)
Assert(cap1 >= 64 && ObjGetCapacity(obj) >= 64, A_LineNumber)
Throws(() => ObjSetCapacity(obj, -1), A_LineNumber, MemoryError)
Throws(() => ObjSetCapacity(obj, 0x100000000), A_LineNumber, MemoryError)
AssertEq(ObjGetCapacity(obj), cap1, A_LineNumber)

count := 0
for name, value in ObjOwnProps(obj)
{
	if ((name = "a" && value = 1) || (name = "b" && value = 2))
		count += 1
}

Assert(count = 2, A_LineNumber)

AssertEq(ObjOwnPropCount(obj), 2, A_LineNumber)

baseObj := { c: 3 }
ObjSetBase(obj, baseObj)

Assert(HasBase(obj, baseObj), A_LineNumber)

gotBase := ObjGetBase(obj)
Assert(gotBase.c = 3, A_LineNumber)

Assert(obj.c = 3, A_LineNumber)

; As in AutoHotkey, a base of another native type, or one that would make a loop, is an invalid base, and a value
; which is no object is the wrong type.
Throws(() => ObjSetBase({ d: 4 }, []), A_LineNumber, ValueError)

Throws(() => ObjSetBase(Any.Prototype, Object.Prototype), A_LineNumber, ValueError)

Throws(() => ObjSetBase(1, Object.Prototype), A_LineNumber, TypeError)

o1 := {}
o2 := {}
ObjSetBase(o1, o2)

Throws(() => ObjSetBase(o2, o1), A_LineNumber, ValueError)

AssertEq(ObjGetBase("x"), String.Prototype, A_LineNumber)

o3 := {}
Throws(() => (o3.Base := 1), A_LineNumber, TypeError)

o4 := {}
defined := DefineProp(o4, "answer", {Value: 42})
Assert(defined = o4 && o4.answer = 42, A_LineNumber)

base4 := {inherited: true}
ObjSetBase(o4, base4)
Assert(HasProp(o4, "answer") && HasProp(o4, "inherited")
	&& !HasProp(o4, "missing") && !HasProp(0, "Base"), A_LineNumber)
AssertEq(HasProp.MinParams, 2, A_LineNumber)
AssertEq(HasProp.MaxParams, 2, A_LineNumber)
Throws(() => HasProp.Call(o4, "answer", 0), A_LineNumber, Error)

; A literal's unset value defines no property, and deleting a dynamic property returns an empty string.
LiteralOf(v?) => {a: 1, b: (v?)}
AssertEq(ObjOwnPropCount(LiteralOf()), 1, A_LineNumber)
dynamicHolder := {}
dynamicHolder.DefineProp("p", {Get: (this) => 1})
AssertEq(dynamicHolder.DeleteProp("p"), "", A_LineNumber)

for proto in [Array.Prototype, Map.Prototype]
{
	Assert(!proto.HasOwnProp("Clone"), A_LineNumber)
	AssertEq(proto.Clone.Name, "Object.Prototype.Clone", A_LineNumber)
}

; A script Clone override can delegate to Object.Clone without sharing native storage or recursing.
class CloneArray extends Array
{
	Clone() => Object.Prototype.Clone.Call(this)
}

class CloneMap extends Map
{
	Clone() => Object.Prototype.Clone.Call(this)
}

mapSource := CloneMap()
mapSource.CaseSense := "Off"
mapSource.Default := "fallback"
mapSource.Set(1, 1, 2, {Value: 2}, "Key", 3)

for original in [CloneArray(1, {Value: 2}), mapSource]
{
	original.Note := "original"
	original.Capacity := 32
	copy := original.Clone()
	Assert(copy !== original && Type(copy) == Type(original) && ObjGetBase(copy) == ObjGetBase(original), A_LineNumber)
	AssertEq(copy.Capacity, original.Capacity, A_LineNumber)
	copy[1] := 8
	copy.Note := "copy"
	AssertEq(original[1], 1, A_LineNumber)
	AssertEq(original.Note, "original", A_LineNumber)
	Assert(copy[2] == original[2], A_LineNumber)

	if copy is Map
	{
		AssertEq(copy["KEY"], 3, A_LineNumber)
		AssertEq(copy["missing"], "fallback", A_LineNumber)
	}
}

Throws(() => Object.Prototype.Clone.Call(Buffer(1)), A_LineNumber, TypeError)

FileAppend "pass", "*"
