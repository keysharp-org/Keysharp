; Transpiled into project/ by scripts/refresh-export-guard.ps1, which CSharpProjectExportTests.EarlierExportBuildsAndRuns
; builds and runs against the current runtime. Its output does not change when the project is refreshed.
#ErrorStdOut
#Warn All, StdOut
#Warn StdOut
#Import "lib" as Lib
#Import "lib" { Rect, Swap }
#Import Extra { Twice }
#Startup FileAppend("startup-main,", "*")
FileAppend("auto-main,", "*")
Out := []
Nums := [3]
Out.Push(Lib.Add(1, 2), Lib.Add(Nums*))
First := "a", Second := "b"
Swap(&First, &Second)
Out.Push(First Second, Rect(2, 3).Describe(), Lib.Shape().Describe(), Lib.Shape.Count)
Counter() {
	Calls := 0
	return () => ++Calls
}
Next := Counter()
Next()
Out.Push(Next())
Tick() {
	static Ticks := 0
	return ++Ticks
}
Tick()
Out.Push(Tick())
Pairs := ""
for Key, Value in Map("x", 1, "y", 2)
	Pairs .= Key Value
Out.Push(Pairs, StrReplace(Sort("c`na`nb"), "`n", "+"))
if RegExMatch("key=42", "(\w+)=(\d+)", &Found)
	Out.Push(Found[1] Found[2])
Grade(Score) {
	switch {
		case Score >= 90: return "A"
		case Score >= 80: return "B"
		default: return "C"
	}
}
Out.Push(Grade(95) Grade(85) Grade(10))
Trail := ""
try
	Lib.Fail()
catch ValueError as Problem
	Trail .= Problem.Message "@" Problem.Line
finally
	Trail .= "+finally"
Out.Push(Trail)
Sum := 0
Loop 10 {
	if (A_Index = 3)
		continue
	if (A_Index > 5)
		break
	Sum += A_Index
}
Out.Push(Sum)
class Bag {
	__Get(Name, Params) => "get:" Name
	__Call(Name, Params) => "call:" Name Params.Length
}
Out.Push(Bag().Anything, Bag().Do(1, 2), Twice(21), Format("{:.2f}", 3.14159), Type(1.5), A_IsCompiled ? "compiled" : "source")
Text := ""
for Item in Out
	Text .= (A_Index > 1 ? "," : "") Item
FileAppend(Text, "*")

#Module Extra
Twice(Number) => Number * 2
