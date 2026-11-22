#ErrorStdOut
#Warn All, StdOut

; Every unit-graph module records its #Startup section and its body here. A static keeps the record valid before
; this module's own body runs, which the phase barriers place after every #Startup section.
Add(Event := "") {
    static Events := ""
    Events .= Event
    return Events
}
