#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#Include <assert>

data := Buffer(5, 0)
loop data.Size
	NumPut("UChar", A_Index, data, A_Index - 1)

; An object supplies its own bound even when a requested size is given.
for source in [{Ptr: data.Ptr}, {Ptr: data.Ptr, Size: "invalid"}, {Ptr: data.Ptr, Size: {}}]
	Throws(() => ClipboardAll(source, 3), A_LineNumber, ValueError)
AssertEq(ClipboardAll({Ptr: data.Ptr, Size: 0}, 3).Size, 0, A_LineNumber)
AssertEq(ClipboardAll({Ptr: data.Ptr, Size: -1}, 3).Size, 0, A_LineNumber)

metadataErrors := []
continueSizeError := (problem, mode) => (metadataErrors.Push(Type(problem)), -1)
OnError(continueSizeError)
try continued := ClipboardAll({Ptr: data.Ptr, Size: "invalid"}, 3)
finally OnError(continueSizeError, 0)
AssertEq(continued.Size, 0, A_LineNumber)
AssertEq(metadataErrors.Length, 1, A_LineNumber)
AssertEq(metadataErrors[1], "ValueError", A_LineNumber)

bounded := ClipboardAll({Ptr: data.Ptr, Size: "2"}, 4)
AssertEq(bounded.Size, 2, A_LineNumber)
AssertEq(NumGet(bounded, 1, "UChar"), 2, A_LineNumber)

; A raw address instead takes its bound from the requested size.
copied := ClipboardAll(data.Ptr, 3)
AssertEq(copied.Size, 3, A_LineNumber)
loop copied.Size
	AssertEq(NumGet(copied, A_Index - 1, "UChar"), A_Index, A_LineNumber)

FileAppend "pass", "*"
