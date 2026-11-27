#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#Include <assert>
#Include <testpaths>

path := TestFixturePath("DirCopy")
val := FileGetAttrib(path)

AssertEq(val, "D", A_LineNumber)

val := FileGetAttrib(path . "/file1.txt")

#if WINDOWS
	AssertEq("A", val, A_LineNumber)
#else
	AssertEq("N", val, A_LineNumber)
#endif

val := FileGetAttrib(path . "/file2.txt")

#if WINDOWS
	AssertEq("A", val, A_LineNumber)
#else
	AssertEq("N", val, A_LineNumber)
#endif

val := FileGetAttrib(path . "/file3txt")

#if WINDOWS
	AssertEq("A", val, A_LineNumber)
#else
	AssertEq("N", val, A_LineNumber)
#endif

Loop Files, path . "/file3txt"
{
	AssertEq(FileGetAttrib(), val, A_LineNumber)
	Throws(() => FileGetAttrib(""), A_LineNumber, ValueError)
}

Throws(() => FileGetAttrib(), A_LineNumber, ValueError)
Throws(() => FileGetAttrib(path . "/missing-file"), A_LineNumber, OSError)
#if WINDOWS
	AssertEq(A_LastError, 2, A_LineNumber)
#endif

FileAppend "pass", "*"
