#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
; Return shapes a debug build wraps, each checked against its result.
results := []
results.Push(Mixed(true) " " Mixed(false))
results.Push(Nothing() ?? "unset")
results.Push(Bare())
results.Push(Arrow(2))
results.Push(InFinally())
results.Push(LoopReturn())
results.Push(Box(3).Value)
results.Push(Box(4).Twice())
results.Push(Box.Make().Value)
results.Push(Outer())
results.Push(Recurse(4))
results.Push(Dynamic())
sack := Bag()
sack["a"] := 1
sack.Size := 9
results.Push(sack["a"] " " sack["z"] " " sack.Size)
out := ""
for value in results
	out .= value ","
FileAppend out, "*"

Mixed(flag) => flag ? 0 : "text"

Nothing() {
	return unset
}

Bare() {
	x := 1
	return
}

Arrow(n) => n * 21

InFinally() {
	try
		return "try"
	finally
		x := 1
}

LoopReturn() {
	Loop 5
		if (A_Index = 3)
			return A_Index
}

class Box {
	__New(value) {
		this.Value := value
	}

	Twice() {
		return this.Value * 2
	}

	static Make() => Box(5)
}

class Bag {
	__New() {
		this.store := Map()
	}

	Size {
		get => this.store.Count
		set {
			return value
		}
	}

	__Item[key] {
		get {
			if (this.store.Has(key))
				return this.store[key]
			return "none"
		}
		set => this.store[key] := value
	}
}

Outer() {
	count := 1
	Inner() => count + 1
	return Inner()
}

Recurse(n) => n <= 1 ? 1 : n * Recurse(n - 1)

Dynamic() {
	name := "word"
	word := "dyn"
	return %name%
}
