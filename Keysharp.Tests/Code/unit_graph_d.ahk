#ErrorStdOut
#Warn All, StdOut
#Import "unit_graph_log" { Add }
#Import "unit_graph_c" as C
#Startup Add("startup-d,")
Add("auto-d,")

Name() => "d"
FromC() => C.Name()
