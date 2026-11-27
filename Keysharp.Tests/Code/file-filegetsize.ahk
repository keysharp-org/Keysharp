#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#Include <assert>
#Include <testpaths>

dir := TestFixturePath("DirCopy/file1.txt")
size := FileGetSize(dir)

AssertEq(size, 14, A_LineNumber)

size := FileGetSize(dir, "k")

AssertEq(size, 0, A_LineNumber)
	
size := FileGetSize(dir, "m")

AssertEq(size, 0, A_LineNumber)
	
size := FileGetSize(dir, "g")

AssertEq(size, 0, A_LineNumber)
	
size := FileGetSize(dir, "t")

AssertEq(size, 0, A_LineNumber)

AssertEq(FileGetSize(dir, "Bytes"), 14, A_LineNumber)
AssertEq(FileGetSize(TestFixturePath("DirCopy")), 0, A_LineNumber)
Throws(() => FileGetSize(dir, "x"), A_LineNumber, ValueError)
Throws(() => FileGetSize(dir . ".missing", "x"), A_LineNumber, OSError)
Throws(() => FileGetSize(""), A_LineNumber, ValueError)

FileAppend "pass", "*"
