#NoTrayIcon
#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#Include <assert>

DefaultLine := A_LineNumber + 1
DefaultSite(Value := Mod(1, 0)) => Value
CheckErrorSite(DefaultSite, DefaultLine)

ByRefDefaultLine := A_LineNumber + 1
ByRefDefaultSite(&Value := Mod(1, 0)) => Value
CheckErrorSite(ByRefDefaultSite, ByRefDefaultLine)

ArrowLine := A_LineNumber + 1
ArrowSite() => Mod(1, 0)
CheckErrorSite(ArrowSite, ArrowLine)

FieldLine := A_LineNumber + 2
class FieldSite {
	Value := Mod(1, 0)
}
CheckErrorSite(() => FieldSite(), FieldLine)

UntilLine := A_LineNumber + 4
UntilSite() {
	Loop {
	}
	until Mod(1, 0)
}
CheckErrorSite(UntilSite, UntilLine)

CaseLine := A_LineNumber + 3
CaseSite() {
	switch 1 {
	case Mod(1, 0): return 1
	}
}
CheckErrorSite(CaseSite, CaseLine)

InstanceLine := A_LineNumber + 2
class LineFields {
	Instance := A_LineNumber
	static StaticLine := A_LineNumber
}
AssertEq(LineFields().Instance, InstanceLine, A_LineNumber)
AssertEq(LineFields.StaticLine, InstanceLine + 1, A_LineNumber)

FileAppend "pass", "*"

CheckErrorSite(Callback, ExpectedLine) {
	try Callback()
	catch as Problem {
		AssertEq(Problem.Line, ExpectedLine, A_LineNumber)
		AssertEq(Problem.File, A_LineFile, A_LineNumber)
		return
	}
	Assert(false, A_LineNumber)
}
