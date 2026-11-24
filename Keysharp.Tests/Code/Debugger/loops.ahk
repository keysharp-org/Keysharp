#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
seen := ""
Loop 4 {
	if (A_Index = 2)
		continue
	if (A_Index = 4)
		break
	seen .= A_Index
}
FileAppend seen, "*"
