#ErrorStdOut
#Warn All, StdOut
#Import "unit_graph_log" { Add }
#Import "unit_graph_b" { Base }
#Import Export "unit_graph_b" { Next as BNext, Count as Relayed }
#Import Export "unit_graph_b" { * }
#Startup Add("startup-a,")
Add("auto-a,")

class ABox extends Base {
    Kind() => "a:" super.Kind()
}
