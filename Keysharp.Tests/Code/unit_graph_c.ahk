#ErrorStdOut
#Warn All, StdOut
#Import "unit_graph_log" { Add }
#Import "unit_graph_d" as D
#Startup Add("startup-c,")
Add("auto-c,")

Name() => "c"
FromD() => D.Name()
