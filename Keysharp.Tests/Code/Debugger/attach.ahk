#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
; A script a debugger attaches to while it runs. It ends itself should a test leave it running.
Persistent
#if WINDOWS
attachable := Gui(, "Keysharp attach fixture")
#endif
ticks := 0
SetTimer(Tick, 20)
SetTimer(() => ExitApp(), -30000)

Tick() {
	global ticks
	ticks += 1
}
