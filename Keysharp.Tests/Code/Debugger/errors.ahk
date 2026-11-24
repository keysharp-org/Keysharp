#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
OnError(Ignore)
try
	throw ValueError("caught")
catch
	caught := 1
x := Integer("abc")
FileAppend "done", "*"

Ignore(e, mode) {
	return -1
}
