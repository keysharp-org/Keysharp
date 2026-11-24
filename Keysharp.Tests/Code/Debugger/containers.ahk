#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
arr := [10, "two", [3, 4], unset]
m := Map("k", 1, 2, "v", 'say "hi"', [5])
obj := {name: "x", inner: {deep: 1}}
long := ""
Loop 600
	long .= "é"
pt := Point(1, 2)
done := 1
FileAppend "ok", "*"

class Point {
	__New(x, y) {
		this.x := x
		this.y := y
	}

	Sum() => this.x + this.y
}
