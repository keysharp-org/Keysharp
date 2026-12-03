#ErrorStdOut
#Warn All, StdOut
#Import "a" as A
#Import "a" { Point, Custom }
class Base {
    Kind() => "b.base"
}
struct Boxed {
    P : Point
}
Pair3() => A.Pair(3, 3)
BumpA() => A.Bump()
Cycle() => A.FromA()
DeepFail() {
    try {
        throw Custom("deep")
    } finally {
        done := 1
    }
}
Switched(v) {
    switch v {
        case 1: return "one"
        case 2: return "two"
        case "x": return "ex"
    }
}