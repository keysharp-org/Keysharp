#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon

#MaxThreads 2
#Include <assert>

x := 0

timer1 := TimerHandler
SetTimer(timer1, 20)

TimerHandler(*)
{
global
	x++

	if (x == 5)
	{
		SetTimer(timer1, 0)
	}
}

deadline := A_TickCount + 5000
while x < 5 && A_TickCount < deadline
	Sleep(10)
Sleep(100) ; Leave time for an incorrectly enabled timer to fire again.
; Stop before reusing x, so a failed assertion cannot leave the script persistent.
SetTimer(timer1, 0)

AssertEq(x, 5, A_LineNumber)

x := 0
timer2 := TimerHandler2
SetTimer(timer2, 10)

TimerHandler2(*)
{
global x
	x++
	SetTimer(A_EventInfo.Callback, 0)

}

deadline := A_TickCount + 5000
while x < 1 && A_TickCount < deadline
	Sleep(10)
Sleep(100)
SetTimer(timer2, 0)

AssertEq(x, 1, A_LineNumber)

x := 0

SetTimer(TimerHandler3, -10) ; Ensure only one timer gets created because the handler is cached.
SetTimer(TimerHandler3, -20)

TimerHandler3()
{
	global x
	x++
}

deadline := A_TickCount + 5000
while x < 1 && A_TickCount < deadline
	Sleep(10)
Sleep(50)
SetTimer(TimerHandler3, 0)

AssertEq(x, 1, A_LineNumber)

x := 0
SetTimer(TimerHandler3, -1) ; Ensure the timer is called immediately if the period is 1
Sleep(-1)

AssertEq(x, 1, A_LineNumber)

x := 0
SetTimer(TimerHandler3,, 3) ; A timer created with only a priority starts due, then repeats every 250 ms.
Sleep(-1)
SetTimer(TimerHandler3, 0)

AssertEq(x, 1, A_LineNumber)

x := 0, doDelayEnd := 0
; Fill max threads with TimerHandler4, and ensure TimerHandler3 is queued behind it.
SetTimer(TimerHandler3, -30)
SetTimer(TimerHandler4, -1)
Sleep(-1)

TimerHandler4() {
	global
	Sleep(80)
	doDelayEnd := A_TickCount
}

; Sleep(-1) returns only once TimerHandler4 has finished, so only unwinding the dispatch separates that stamp
; from this line. A return that skipped the handler leaves doDelayEnd at 0, which no tolerance hides.
Assert(doDelayEnd != 0 && A_TickCount - doDelayEnd < 50, A_LineNumber)

; TimerHandler3 came due while TimerHandler4 held the thread, so it must be queued rather than dropped, and
; must still run exactly once. WHEN it runs is deliberately not asserted: Keysharp drains it before Sleep(-1)
; returns, while AutoHotkey v2.0.26 leaves it queued until the script sleeps again.
Sleep(100)

AssertEq(x, 1, A_LineNumber)

; A repeating timer with a period of 1 runs at the pace of AHK's timer check, not back to back.
ticks := 0
SetTimer(Tick, 1)
Sleep(200)
SetTimer(Tick, 0)
Assert(ticks > 0 && ticks < 60, A_LineNumber)

Tick() {
	global ticks
	ticks++
}

FileAppend "pass", "*"
