; Transpiled into project/ by scripts/refresh-export-guard.ps1, which CSharpProjectExportTests.EarlierExportBuildsAndRuns
; builds and runs against the current runtime. Lines matter: the expected output names the line of Fail's throw.
#ErrorStdOut
#Warn All, StdOut
#Warn StdOut
#Startup FileAppend("startup-lib,", "*")
FileAppend("auto-lib,", "*")
Total := 0
Add(Values*) {
	global Total
	for Value in Values
		Total += Value
	return Total
}
Swap(&Left, &Right) {
	Held := Left, Left := Right, Right := Held
}
class Shape {
	static Count := 0
	__New(Name := "shape") {
		Shape.Count++
		this.Name := Name
	}
	Area => 0
	Describe() => Format("{}:{}", this.Name, this.Area)
}
class Rect extends Shape {
	__New(Width, Height) {
		super.__New("rect")
		this.Width := Width, this.Height := Height
	}
	Area => this.Width * this.Height
}
Fail() {
	throw ValueError("lib failure")
}
