#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
r := Fact(3)
n := 5
Bump(&n)
counter := MakeCounter()
counter()
FileAppend r " " n " " A_DebuggerName, "*"

Fact(k) {
	if (k <= 1)
		return 1
	return k * Fact(k - 1)
}

Bump(&v) {
	v += 1
	return
}

MakeCounter() {
	count := 10
	Inc() {
		count += 1
		return count
	}
	return Inc
}
