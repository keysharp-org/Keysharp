#ErrorStdOut
#Warn All, StdOut
Counter := 100
class Base {
    Kind() => "sub.base"
}
Bump() {
    global Counter
    return ++Counter
}