#ErrorStdOut
#Warn All, StdOut
#Import "unit_graph_log" { Add }
#Startup Add("startup-b,")
Add("auto-b,")
Count := 0
Next() {
    global Count
    return ++Count
}
class Base {
    Kind() => "base"
}
class Money {
    __New(Value) => this.Value := Value
    +(Right) {
        if Right = 0
            throw Error("zero money")
        return Money(this.Value + Right)
    }
}
WhereLine() => A_LineNumber
WhereFile() => A_LineFile
DefaultLine(Line := Error("default").Line) => Line
UntilLine() {
    Loop {
    } Until Line := Error("until").Line
    return Line
}
#Import Ks { A_DefaultHotstringCaseSensitive }
#Hotstring C
CaseSensitiveDefault() => A_DefaultHotstringCaseSensitive
