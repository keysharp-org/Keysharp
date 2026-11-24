#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
Counted() {
	static calls := 0
	calls += 1
	return calls
}
