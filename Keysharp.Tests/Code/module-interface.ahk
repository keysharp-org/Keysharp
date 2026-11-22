#NoTrayIcon
#ErrorStdOut
#Warn All, StdOut
#Warn StdOut

; Compiled but never run by CompiledModuleInterfaceTests, which describe the library this binds.
#Import "module_interface_lib" { * }
#Import "module_interface_lib" { Sum as Total, Introduced }

Introduced := Total(1, 2)
