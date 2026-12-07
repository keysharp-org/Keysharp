#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#Include <assert>

; =========================
; module-order.ahk
; A module's body runs once, at its first reference or use of a variable, function or class. [Keysharp]
; =========================

; MainReady is implicitly visible to other modules through the __Main module object.
MainReady := 1

#import Trace
#import Boot
#import Z
#import Late as LateMod
#import Unused
#import Shapes { Circle }
#import Derived { Square }
#import Faulty
#import UntilTail
#import NestedOrderTail
#import ChildFirst:Child as ChildFirstChild

; ---- Startup can reference a module without starting its body.
AssertEq(Trace.Log, "", A_LineNumber)
Requested := Boot
AssertEq(Trace.Log, "Boot,", A_LineNumber)

; ---- Importing a module leaves its body pending; evaluating its object starts it.
Held := Z
AssertEq(Type(Held), "Module", A_LineNumber)
AssertEq(Trace.Log, "Boot,Z,W,", A_LineNumber)

; ---- Z's body uses W, which starts inside it.
AssertEq(Z.Observed, "W executed", A_LineNumber)
AssertEq(Trace.Log, "Boot,Z,W,", A_LineNumber)

; ---- A body runs once.
AssertEq(Z.ObservedW(), "W executed", A_LineNumber)
AssertEq(Held.Observed, "W executed", A_LineNumber)
AssertEq(Trace.Log, "Boot,Z,W,", A_LineNumber)

; ---- Calling a function starts its module before the function runs. Late imports __Main, whose body is still
; running, and sees what it has assigned so far.
AssertEq(LateMod.GetLateBodyRan(), 1, A_LineNumber)
AssertEq(LateMod.GetMainReady(), 1, A_LineNumber)
AssertEq(Trace.Log, "Boot,Z,W,Late,", A_LineNumber)

; ---- Using a class starts its module, also when the class is only the base of another module's class.
Round := Circle()
AssertEq(Trace.Log, "Boot,Z,W,Late,Shapes,", A_LineNumber)
AssertEq(Square().Describe(), "Square of Bases", A_LineNumber)
AssertEq(Trace.Log, "Boot,Z,W,Late,Shapes,Derived,Bases,", A_LineNumber)

; ---- An error ends a body as it ends any thread. The module keeps what the body had done and does not start again.
OnError(Swallow)
AssertEq(Faulty.Before, "set", A_LineNumber)
OnError(Swallow, 0)
AssertEq(Swallowed, "Faulty failed", A_LineNumber)
AssertEq(Faulty.State(), "set,unset", A_LineNumber)
AssertEq(Trace.Log, "Boot,Z,W,Late,Shapes,Derived,Bases,Faulty,", A_LineNumber)

Swallow(Failure, Mode) {
	global Swallowed := Failure.Message
	return 1
}

; ---- A parent importing its nested module starts it from its own body; nesting alone starts nothing.
AssertEq(NestedOrderTail.Observed, "child,parent", A_LineNumber)
AssertEq(ChildFirstChild.ObservedParent, "parent ran", A_LineNumber)

; ---- A module body, here the last one in the file, may end with Loop...Until. [v2.1-alpha.32]
AssertEq(UntilTail.Count, 3, A_LineNumber)

; ---- A module nothing used never ran.
AssertEq(InStr(Trace.Log, "Unused"), 0, A_LineNumber)

FileAppend "pass", "*"

#Module Trace
Log := ""
Add(Name) {
	global Log .= Name ","
}

#Module Boot
#import Trace
#Startup A_ThisModule
Trace.Add("Boot")

#Module W
#import Trace
Trace.Add("W")
WState := "W executed"
GetWState() => WState

#Module Z
#import Trace
#import W
Trace.Add("Z")
Observed := W.GetWState()
ObservedW() => Observed

#Module Late
#import Trace
#import __Main as Main
Trace.Add("Late")
GetMainReady() => Main.MainReady
GetLateBodyRan() => (IsSet(LateBodyRan) ? LateBodyRan : "")
LateBodyRan := 1

#Module Unused
#import Trace
Trace.Add("Unused")

#Module Shapes
#import Trace
Trace.Add("Shapes")
class Circle {
}

#Module Bases
#import Trace
Trace.Add("Bases")
Name := "Bases"
class Shape {
	Describe() => Type(this) " of " Name
}

#Module Derived
#import Trace
#import Bases
Trace.Add("Derived")
class Square extends Bases.Shape {
}

#Module Faulty
#import Trace
Trace.Add("Faulty")
Before := "set"
if Before
	throw Error("Faulty failed")
After := "never"
State() => Before "," (IsSet(After) ? After : "unset")

#Module NestedOrder:Child
Ran := "child"

#Module NestedOrder
#import NestedOrder:Child
Ran := Child.Ran ",parent"

#Module NestedOrderTail
#import NestedOrder
Observed := NestedOrder.Ran

#Module ChildFirst
Ran := "parent ran"

#Module ChildFirst:Child
#import ChildFirst
ObservedParent := ChildFirst.Ran

#Module UntilTail
Count := 0
Loop
	Count++
Until Count = 3
