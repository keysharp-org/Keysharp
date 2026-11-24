#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
ticks := 0
limit := 1000000
SetTimer(() => ExitApp(99), -15000)
SetTimer Tick, 10
Sleep 100
marker := ticks
Loop {
}

Tick() {
	global ticks
	ticks += 1
	if (ticks >= limit) {
		FileAppend "done", "*"
		ExitApp
	}
}
