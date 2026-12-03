#ErrorStdOut
#Warn All, StdOut
#Import "b" as B
Counter := 0
Trace := "a,"
class Base {
    static Count := 3
    static __New() {
        global Trace
        Trace .= this.Prototype.__Class ","
    }
    Kind() => "a.base"
    Value {
        get => 1
    }
    static Make() => A_ThisFunc
    class Nested {
    }
}
class Pair {
    __New(X, Y) {
        this.X := X, this.Y := Y
    }
    +(Right) => Pair(this.X + Right.X, this.Y + Right.Y)
}
struct Point {
    X : Int32
    Y : Int32
}
class Custom extends Error {
}
Make() => () => "made"
Fail(message) {
    throw ValueError(message)
}
Id(x) => x
Opt(a, b := 9) => a + b
Bump() {
    global Counter
    return ++Counter
}
Closure(n) {
    Inner(m) => n * m
    return Inner
}
File() => A_LineFile
Line() => A_LineNumber
Log() => Trace
FromA() => "cycle"