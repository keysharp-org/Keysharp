#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
count := 40
Value() {
	global count
	count += 2
	return count
}
