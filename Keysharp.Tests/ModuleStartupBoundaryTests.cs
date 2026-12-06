namespace Keysharp.Tests;

public class ModuleStartupBoundaryTests : TestRunner
{
	private const string Directives = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#NoTrayIcon\n#SingleInstance Off\n";

	[TestCase("function"), TestCase("class"), TestCase("named-class"), TestCase("dynamic-class"), TestCase("nested-class"), TestCase("base"), TestCase("timer")]
	[TestCase("prototype-startup"), TestCase("prototype-body"), TestCase("prototype-factory"), Category("Module")]
	public void EscapedStartupValue(string use)
	{
		var invoke = use switch
		{
			"function" => "PublishedCallback()",
			"class" or "prototype-startup" or "prototype-body" => "Instance := PublishedClass()",
			"named-class" => "Captured := Empty",
			"dynamic-class" => "Name := \"Empty\"\nCaptured := Library.%Name%",
			"nested-class" => "Captured := PublishedClass.Inner",
			"prototype-factory" => "Factory := Class(\"Factory\")\nFactory.Prototype := PublishedClass.Prototype\nInstance := Factory()",
			"base" => "Captured := Child",
			_ => "SetTimer(PublishedCallback, -1)\nDeadline := A_TickCount + 2000\n"
				+ "while !Observed && A_TickCount < Deadline\n    Sleep(10)\n"
				+ "if !Observed\n    throw Error(\"The startup callback did not run\")",
		};
		var source = Directives + $$"""
			#Import Library
			#Startup Started := false
			{{(use is "named-class" or "base" ? "#Import Library { Empty }" : "")}}
			if Started || Configured != "configured"
			    throw Error("Own startup components started the module body")
			Observed := false
			{{invoke}}
			{{(use is "prototype-startup" or "prototype-body" ? "if !(Instance is Array)\n    throw Error(\"Construction used an outdated prototype\")" : "")}}
			if !Started
			    throw Error("An escaped startup value bypassed module initialization")
			Requested := Library
			if Library.Runs != 1
			    throw Error("The prepared module body ran again")
			FileAppend("pass", "*")
			Publish(Callback, Klass, Ready) {
			    global PublishedCallback := Callback, PublishedClass := Klass, Configured := Ready
			}
			{{(use == "base" ? "class Child extends Empty {\n}" : "")}}
			#Module Library
			#Import __Main as Main
			#Startup Seed := 7
			#Startup Runs := 0
			#Startup Prepare()
			Runs += 1
			{{(use == "prototype-body" ? "Empty.Prototype := Array.Prototype" : "")}}
			BodyReady := true
			Main.Started := true
			Prepare() {
			    Scratch := Empty()
			    Main.Publish(Observe, Empty, OwnHelper())
			    {{(use == "prototype-startup" ? "Empty.Prototype := Array.Prototype" : "")}}
			    if IsSet(BodyReady)
			        throw Error("An own startup call initialized its body")
			}
			OwnHelper() => Seed + Empty.Inner().Read() == 12 ? "configured" : "fail"
			Observe() {
			    if !BodyReady
			        throw Error("A callback entered before its module body")
			    Main.Observed := true
			}
			class Empty {
			    class Inner extends Base {
			    }
			}
			class Base {
			    static Value := 5
			    Read() => Base.Value
			}
			""";
		Assert.That(RunScript(source, "module_startup_escaped_" + use, true, false), Is.EqualTo("pass"));
	}

	[Test, Category("Module")]
	public void CallbackInterruptsOwnStartup()
	{
		var source = Directives + """
			#Import Library
			#Startup BodyRuns := 0
			if BodyRuns != 1 || !Observed
			    throw Error("A startup callback did not request its module body")
			FileAppend("pass", "*")
			Record() {
			    global Observed := true
			}
			#Module Library
			#Import __Main as Main
			#Import __Main { BodyRuns }
			#Startup WaitForTimer()
			BodyReady := true
			BodyRuns += 1
			WaitForTimer() {
			    if IsSet(BodyReady)
			        throw Error("Startup started its module body")
			    Main.Observed := false
			    SetTimer(Observe, -1)
			    Deadline := A_TickCount + 2000
			    while !Main.Observed && A_TickCount < Deadline
			        Sleep(10)
			    if !Main.Observed
			        throw Error("The callback did not interrupt startup")
			    if IsSet(BodyReady)
			        throw Error("The callback bypassed the bootstrap barrier")
			}
			Observe() => Main.Record()
			""";
		Assert.That(RunScript(source, "module_startup_interrupted", true, false), Is.EqualTo("pass"));
	}
}
