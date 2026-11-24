#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
plugin := Module.Import("imported.ahk")
FileAppend(plugin.Value(), "*")
