#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#Import "wildcard_lib" { * }
#Import "AHK" { * }
Show() {
	return Twice(3) Custom()
}
FileAppend Show(), "*"

#Module AHK
Custom() => "!"
