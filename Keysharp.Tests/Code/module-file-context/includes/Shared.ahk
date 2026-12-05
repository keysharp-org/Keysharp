#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#Import "" as Empty
#Import ":" as Colon
#Import __Init as Initial
#Import X as Bare
#Import ":X" as Relative
#Import "Peer.ahk" as Peer
return [Empty, Colon, Initial, Bare, Relative, A_ThisModule, Peer]
