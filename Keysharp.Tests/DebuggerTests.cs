using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Xml.Linq;
using Keysharp.Runtime.Debugging;

namespace Keysharp.Tests;

/// <summary>
/// The DBGp engine /Debug starts, driven as an IDE drives it: each test listens on a loopback port, runs a fixture from
/// Code/Debugger compiled with debug instrumentation, and holds the conversation on another thread. A fixture that must
/// reach a point before the IDE acts announces it with OutputDebug, so no test depends on timing.
/// </summary>
[TestFixture, Category("Debugger"), Category("Curated")]
public class DebuggerTests : TestRunner
{
	private const int TimeoutMs = 20000;

	[Test]
	public void LaunchAndExit()
	{
		var output = Debug("session", ide =>
		{
			Assert.That((string)ide.Init.Attribute("language"), Is.EqualTo("AutoHotkey"));
			Assert.That(Dbgp.PathFromUri((string)ide.Init.Attribute("fileuri")), Is.EqualTo(Fixture("session")).IgnoreCase);
			Assert.That(ide.Init.Element("engine")?.Value, Is.EqualTo("Keysharp"));
			Assert.That(ide.Command("feature_get -n language_version").Value, Is.EqualTo(Accessors.A_AhkVersion));
			Assert.That((string)ide.Command("feature_get -n no_such_feature").Attribute("supported"), Is.EqualTo("0"));
			Assert.That((string)ide.Command("feature_get -n breakpoint_types").Value, Is.EqualTo("line exception"));
			Assert.That((string)ide.Command("feature_set -n max_depth -v 1").Attribute("success"), Is.EqualTo("1"));
			// Standard output already reaches the process's stdout, so its redirection is reported as unsupported.
			Assert.That((string)ide.Command("stdout -c 2").Attribute("success"), Is.EqualTo("0"));
			Assert.That((string)ide.Command("stderr -c 2").Attribute("success"), Is.EqualTo("1"));
			Assert.That((string)ide.Command("property_set -n A_DebuggerName -c 1", "Tester").Attribute("success"), Is.EqualTo("1"));
			Assert.That((string)ide.Command("property_set -n no_such_variable -c 1", "1").Attribute("success"), Is.EqualTo("0"));
			Assert.That(ErrorCode(ide.Command("eval", "1+1")), Is.EqualTo(4));
			Assert.That(ErrorCode(ide.Command("status -x \"unterminated")), Is.EqualTo(1));
			Assert.That(ErrorCode(ide.Command("feature_get -n \u0001")), Is.EqualTo(998));
			Assert.That((string)ide.Command("status").Attribute("status"), Is.EqualTo("starting"));

			Assert.That((string)ide.Command("step_into").Attribute("status"), Is.EqualTo("break"));
			Assert.That(ide.Stack(), Is.EqualTo(new[] { "Auto-execute thread:4" }));
			Assert.That((string)ide.Command("status").Attribute("status"), Is.EqualTo("break"));
			Assert.That(ide.Variable("r", context: 1).Type, Is.EqualTo("undefined"));
			// The global context lists built-in variables apart from the script's, as AutoHotkey does.
			var builtin = ide.Command("context_get -c 1").Elements("property").Single(p => (string)p.Attribute("name") == "A_ScriptName");
			Assert.That((string)builtin.Attribute("facet"), Is.EqualTo("Builtin"));
			Assert.That(ide.Variable("A_ScriptName", context: 1).Value, Is.EqualTo("session.ahk"));
			Assert.That((string)ide.Command("run").Attribute("status"), Is.EqualTo("stopped"));
		});
		Assert.That(output, Is.EqualTo("6 6 Tester"));
	}

	[Test]
	public void BreakpointsStepsAndFrames()
	{
		var output = Debug("session", ide =>
		{
			var file = VsCodeUri(Fixture("session"));
			// A breakpoint on a line without a statement moves to the next one that has one, as AutoHotkey places it.
			var id = (string)ide.Command($"breakpoint_set -t line -f {file} -n 10").Attribute("id");
			Assert.That((string)ide.Command("breakpoint_get -d " + id).Element("breakpoint").Attribute("lineno"), Is.EqualTo("12"));
			var other = (string)ide.Command($"breakpoint_set -t line -f {file} -n 14").Attribute("id");
			Assert.That(ErrorCode(ide.Command($"breakpoint_update -d {id} -n 14")), Is.EqualTo(202));
			ide.Command("breakpoint_remove -d " + other);
			Assert.That(ErrorCode(ide.Command($"breakpoint_set -t line -f {file} -n 400")), Is.EqualTo(202));
			Assert.That(ErrorCode(ide.Command($"breakpoint_set -t conditional -f {file} -n 12", "k = 1")), Is.EqualTo(201));
			ide.Command($"breakpoint_update -d {id} -s disabled");
			Assert.That((string)ide.Command("breakpoint_list").Element("breakpoint").Attribute("state"), Is.EqualTo("disabled"));
			ide.Command($"breakpoint_update -d {id} -s enabled");

			ide.Command("run");
			Assert.That(ide.Stack(), Is.EqualTo(new[] { "Fact():12", "Auto-execute thread:4" }));
			Assert.That(ide.Variable("k").Value, Is.EqualTo("3"));
			ide.Command("run");
			Assert.That(ide.Stack(), Is.EqualTo(new[] { "Fact():12", "Fact():14", "Auto-execute thread:4" }));
			Assert.That(ide.Variable("k").Value, Is.EqualTo("2"));
			// An older frame keeps its own locals.
			Assert.That(ide.Locals(depth: 1)["k"], Is.EqualTo("3"));
			Assert.That(ErrorCode(ide.Command("context_get -c 0 -d 9")), Is.EqualTo(301));

			ide.Command("breakpoint_remove -d " + id);
			Assert.That(ErrorCode(ide.Command("breakpoint_get -d " + id)), Is.EqualTo(205));
			// Stepping out stops at the line which made the call, in each caller in turn.
			ide.Command("step_out");
			Assert.That(ide.Stack(), Is.EqualTo(new[] { "Fact():14", "Auto-execute thread:4" }));
			Assert.That(ide.Locals()["k"], Is.EqualTo("3"));
			ide.Command("step_out");
			Assert.That(ide.Stack(), Is.EqualTo(new[] { "Auto-execute thread:4" }));
			ide.Command("step_over");
			ide.Command("step_over");
			ide.Command("step_into");
			Assert.That(ide.Stack(), Is.EqualTo(new[] { "Bump():18", "Auto-execute thread:6" }));
			Assert.That(ide.Variable("v").Value, Is.EqualTo("5"));
			ide.Command("step_over");
			Assert.That(ide.Stack()[0], Is.EqualTo("Bump():19"));
			Assert.That(ide.Variable("v").Value, Is.EqualTo("6"));
			// Stepping over the function's last statement stops back at its call, then moves on.
			ide.Command("step_over");
			Assert.That(ide.Stack(), Is.EqualTo(new[] { "Auto-execute thread:6" }));
			ide.Command("step_over");
			Assert.That(ide.Stack(), Is.EqualTo(new[] { "Auto-execute thread:7" }));
			Assert.That(ide.Variable("n", context: 1).Value, Is.EqualTo("6"));
			ide.Command("step_over");
			ide.Command("step_into");
			var stack = ide.Stack();
			Assert.That(stack[0], Does.EndWith(":25").And.Contain("Inc").IgnoreCase);
			Assert.That(ide.Locals()["count"], Is.EqualTo("10"));
			ide.Command("run");
		});
		Assert.That(output, Is.EqualTo("6 6 "));
	}

	[Test]
	public void LoopsBreakAndContinue()
	{
		var output = Debug("loops", ide =>
		{
			var lines = new List<int>();

			while ((string)ide.Command("step_into").Attribute("status") == "break")
			{
				var stack = ide.Stack();
				Assert.That(stack, Is.Not.Empty, "a step stopped with no frame after lines " + string.Join(",", lines));
				lines.Add(int.Parse(stack[0].Split(':')[1]));
			}

			// Each iteration stops at the loop again before its test, and a continue or break is a statement of its own.
			Assert.That(lines, Is.EqualTo(new[] { 4, 5, 6, 8, 10, 5, 6, 7, 5, 6, 8, 10, 5, 6, 8, 9, 12 }));
		});
		Assert.That(output, Is.EqualTo("13"));

		output = Debug("loops", ide =>
		{
			ide.Command($"breakpoint_set -t line -f {VsCodeUri(Fixture("loops"))} -n 10");
			var seen = new List<string>();

			while ((string)ide.Command("run").Attribute("status") == "break")
				seen.Add(ide.Variable("seen", context: 1).Value + "@" + ide.Variable("A_Index", context: 1).Value);

			Assert.That(seen, Is.EqualTo(new[] { "@1", "1@3" }));
		});
		Assert.That(output, Is.EqualTo("13"));
	}

	[Test]
	public void StatementsOnOneLine()
	{
		var output = Debug("one_line", ide =>
		{
			var lines = new List<int>();
			while ((string)ide.Command("step_into").Attribute("status") == "break")
				lines.Add((int)ide.Command("stack_get -d 0").Element("stack").Attribute("lineno"));
			Assert.That(lines, Is.EqualTo(new[] { 4, 5, 5, 5, 6 }));
		});
		Assert.That(output, Is.EqualTo("2"));
	}

	[Test]
	public void BoundedContainers()
	{
		var output = Debug("containers", ide =>
		{
			ide.Command($"breakpoint_set -t line -f {VsCodeUri(Fixture("containers"))} -n 12");
			ide.Command("run");

			// As AutoHotkey, an object's base comes first, as <base>.
			var arr = ide.Property("arr");
			Assert.That(((string)arr.Attribute("classname"), (string)arr.Attribute("numchildren")), Is.EqualTo(("Array", "5")));
			Assert.That(arr.Elements("property").Select(p => (string)p.Attribute("name")), Is.EqualTo(new[] { "<base>", "[1]", "[2]", "[3]", "[4]" }));
			Assert.That((string)arr.Elements("property").First().Attribute("classname"), Is.EqualTo("Array.Prototype"));
			Assert.That((string)arr.Elements("property").Last().Attribute("type"), Is.EqualTo("undefined"));
			// max_depth 1 lists an object's children but not theirs.
			Assert.That(arr.Elements("property").ElementAt(3).Elements("property"), Is.Empty);
			ide.Command("feature_set -n max_depth -v 2");
			Assert.That(ide.Property("arr").Elements("property").ElementAt(3).Elements("property").Count(), Is.EqualTo(3));
			ide.Command("feature_set -n max_depth -v 1");
			Assert.That(ide.Variable("arr[3][2]").Value, Is.EqualTo("4"));
			Assert.That(ide.Variable("arr[-1]").Type, Is.EqualTo("undefined"));
			Assert.That(ide.Variable("arr[9]").Type, Is.EqualTo("undefined"));

			ide.Command("feature_set -n max_children -v 2");
			var page = ide.Property("arr", "-p 1");
			Assert.That(page.Elements("property").Select(p => (string)p.Attribute("fullname")), Is.EqualTo(new[] { "arr[2]", "arr[3]" }));
			ide.Command("feature_set -n max_children -v 1000");

			var map = ide.Property("m");
			var names = map.Elements("property").Select(p => (string)p.Attribute("name")).ToArray();
			Assert.That(names, Is.EquivalentTo(new[] { "<base>", "[2]", "[\"k\"]", "[\"say \"\"hi\"\"\"]" }));
			Assert.That(ide.Variable("m[\"say \"\"hi\"\"\"][1]").Value, Is.EqualTo("5"));
			Assert.That(ide.Variable("m[\"k\"]").Value, Is.EqualTo("1"));
			Assert.That(ide.Variable("obj.inner.deep").Value, Is.EqualTo("1"));
			Assert.That(ide.Property("obj").Elements("property").Select(p => (string)p.Attribute("fullname")), Is.EquivalentTo(new[] { "obj.<base>", "obj.name", "obj.inner" }));

			// A class instance shows its fields, and its base the class's prototype, with the methods stored there.
			var pt = ide.Property("pt");
			Assert.That((string)pt.Attribute("classname"), Is.EqualTo("Point"));
			Assert.That(pt.Elements("property").Select(p => (string)p.Attribute("fullname")), Is.EquivalentTo(new[] { "pt.<base>", "pt.x", "pt.y" }));
			var prototype = ide.Property("pt.<base>");
			Assert.That((string)prototype.Attribute("classname"), Is.EqualTo("Point.Prototype"));
			Assert.That(prototype.Elements("property").Select(p => (string)p.Attribute("name")), Is.SupersetOf(new[] { "<base>", "Sum", "__Class" }));
			Assert.That((string)prototype.Elements("property").Single(p => (string)p.Attribute("name") == "Sum").Attribute("classname"), Is.EqualTo("Func"));
			Assert.That(ide.Variable("pt.<base>.__Class").Value, Is.EqualTo("Point"));
			Assert.That(ide.Set("pt.<base>", "integer", "1"), Is.False, "a base is not replaced");

			// Strings are cut to max_data bytes on a character boundary; size reports the whole UTF-8 length.
			var text = ide.Variable("long");
			Assert.That((text.Size, text.Value.Length), Is.EqualTo((1200, 512)));
			var full = ide.Command("property_value -n long -c 1");
			Assert.That(Encoding.UTF8.GetString(Convert.FromBase64String(full.Value)).Length, Is.EqualTo(600));
			Assert.That(ide.Variable("no_such_variable").Type, Is.EqualTo("undefined"));

			// Values already stored in elements, items and properties can be replaced; nothing is created.
			Assert.That(ide.Set("arr[1]", "integer", "99"), Is.True);
			Assert.That(ide.Variable("arr[1]"), Is.EqualTo(("integer", "99", 2)));
			Assert.That(ide.Set("arr[4]", "string", "now set"), Is.True);
			Assert.That(ide.Variable("arr[4]").Value, Is.EqualTo("now set"));
			Assert.That(ide.Set("m[\"k\"]", "float", "2.5"), Is.True);
			Assert.That(ide.Variable("m[\"k\"]"), Is.EqualTo(("float", "2.5", 3)));
			Assert.That(ide.Set("obj.name", "string", "y"), Is.True);
			Assert.That(ide.Variable("obj.name").Value, Is.EqualTo("y"));
			Assert.That(ide.Set("arr[9]", "integer", "1"), Is.False);
			Assert.That(ide.Set("m[\"absent\"]", "integer", "1"), Is.False);
			Assert.That(ide.Set("obj.absent", "integer", "1"), Is.False);
			Assert.That(ide.Set("m[\"k\"]", "undefined", ""), Is.False, "a Map item cannot be unset");
			Assert.That(ide.Set("done", "undefined", ""), Is.True);
			Assert.That(ide.Variable("done").Type, Is.EqualTo("undefined"));
			Assert.That(ErrorCode(ide.Command("property_set -n done -c 0 -t integer", "x")), Is.EqualTo(3));
			ide.Command("run");
		});
		Assert.That(output, Is.EqualTo("ok"));
	}

	[Test]
	public void ChangingVariables()
	{
		var output = Debug("session", ide =>
		{
			ide.Command($"breakpoint_set -t line -f {VsCodeUri(Fixture("session"))} -n 18");
			ide.Command("run");
			// A ByRef parameter writes through to the caller's variable, and a name the function does not hold is a global.
			Assert.That(ide.Set("v", "integer", "41"), Is.True);
			Assert.That(ide.Set("r", "string", "changed"), Is.True);
			Assert.That(ide.Variable("r", context: 1).Value, Is.EqualTo("changed"));
			// A function is not a variable.
			Assert.That(ide.Set("Bump", "integer", "1", context: 1), Is.False);
			ide.Command("breakpoint_remove -d 1");
			ide.Command("run");
		});
		Assert.That(output, Is.EqualTo("changed 42 "));
	}

	[Test]
	public void ExceptionBreakpoints()
	{
		// Without an exception breakpoint, as in AutoHotkey, errors do not stop the script.
		Assert.That(Debug("errors", ide => Assert.That((string)ide.Command("run").Attribute("status"), Is.EqualTo("stopped"))), Is.EqualTo("done"));

		var output = Debug("errors", ide =>
		{
			var id = (string)ide.Command("breakpoint_set -t exception -x Any").Attribute("id");
			Assert.That((string)ide.Command("breakpoint_get -d " + id).Element("breakpoint").Attribute("type"), Is.EqualTo("exception"));
			Assert.That(ErrorCode(ide.Command($"breakpoint_update -d {id} -n 4")), Is.EqualTo(3));

			// One a try handles stops as an exception, before the catch runs; an unhandled one as an error, before it is reported.
			var caught = ide.Command("run");
			Assert.That(((string)caught.Attribute("status"), (string)caught.Attribute("reason")), Is.EqualTo(("break", "exception")));
			Assert.That(ide.Stack(), Is.EqualTo(new[] { "Auto-execute thread:6" }));
			Assert.That(ide.Variable("caught", context: 1).Type, Is.EqualTo("undefined"));
			var unhandled = ide.Command("run");
			Assert.That(((string)unhandled.Attribute("status"), (string)unhandled.Attribute("reason")), Is.EqualTo(("break", "error")));
			Assert.That(ide.Stack(), Is.EqualTo(new[] { "Auto-execute thread:9" }));
			Assert.That((string)ide.Command("run").Attribute("status"), Is.EqualTo("stopped"));
		});
		Assert.That(output, Is.EqualTo("done"));

		// A temporary one, as in AutoHotkey, is disabled once it fires rather than removed.
		output = Debug("errors", ide =>
		{
			var id = (string)ide.Command("breakpoint_set -t exception -r 1").Attribute("id");
			Assert.That((string)ide.Command("run").Attribute("reason"), Is.EqualTo("exception"));
			Assert.That((string)ide.Command("breakpoint_get -d " + id).Element("breakpoint").Attribute("state"), Is.EqualTo("disabled"));
			Assert.That((string)ide.Command("run").Attribute("status"), Is.EqualTo("stopped"));
		});
		Assert.That(output, Is.EqualTo("done"));
	}

	[Test]
	public void CallbacksHeldWhileStopped()
	{
		var output = Debug("timer", ide =>
		{
			var file = VsCodeUri(Fixture("timer"));
			var marker = (string)ide.Command($"breakpoint_set -t line -f {file} -n 9").Attribute("id");
			ide.Command("run");
			// Proving that something does not happen takes waiting; a timer firing every 10 ms would show in this time.
			var before = ide.Variable("ticks", context: 1).Value;
			Thread.Sleep(300);
			Assert.That(ide.Variable("ticks", context: 1).Value, Is.EqualTo(before), "a timer ran while the script was stopped");

			// Once it continues, the held timer runs, and stops at its breakpoint above the interrupted loop.
			ide.Command("breakpoint_remove -d " + marker);
			var tick = (string)ide.Command($"breakpoint_set -t line -f {file} -n 15").Attribute("id");
			ide.Command("run");
			var stack = ide.Stack();
			Assert.That(stack[0], Is.EqualTo("Tick():15"));
			Assert.That(stack[^1], Does.StartWith("Auto-execute thread:"));
			ide.Command("breakpoint_remove -d " + tick);

			// A break reaches the empty loop, or the timer, at its next statement; it is answered before the run it interrupts.
			var run = ide.Send("run");
			var pause = ide.Send("break");
			var first = ide.NextResponse();
			Assert.That(((string)first.Attribute("command"), (string)first.Attribute("transaction_id")), Is.EqualTo(("break", pause)));
			Assert.That((string)ide.Response(run).Attribute("status"), Is.EqualTo("break"));
			Assert.That(ide.Stack(), Is.Not.Empty);
			Assert.That(ide.Set("limit", "integer", "0", context: 1), Is.True);
			Assert.That((string)ide.Command("run").Attribute("status"), Is.EqualTo("stopped"));
		});
		Assert.That(output, Is.EqualTo("done"));
	}

	[Test]
	public void BreakWhileIdle()
	{
		var output = Debug("idle", ide =>
		{
			ide.Command("stderr -c 1");
			var run = ide.Send("run");
			ide.WaitForOutput("idle");
			var pause = ide.Command("break");
			Assert.That((string)pause.Attribute("status"), Is.EqualTo("break"));
			Assert.That((string)ide.Response(run).Attribute("status"), Is.EqualTo("break"));
			// An idle script stops with no script frame, which an IDE shows as waiting.
			Assert.That(ide.Stack(), Is.Empty);
			Assert.That((string)ide.Command("stop").Attribute("status"), Is.EqualTo("stopped"));
		});
		Assert.That(output, Is.Empty);
	}

	[Test]
	public void BreakDuringSleep()
	{
		var output = Debug("sleep", ide =>
		{
			ide.Command("stderr -c 1");
			var run = ide.Send("run");
			ide.WaitForOutput("sleeping");
			ide.Command("break");
			Assert.That((string)ide.Response(run).Attribute("status"), Is.EqualTo("break"));
			// The wait answers the break at once, with the statement waiting on top.
			Assert.That(ide.Stack(), Is.EqualTo(new[] { "Auto-execute thread:5" }));
			Assert.That((string)ide.Command("stop").Attribute("status"), Is.EqualTo("stopped"));
		});
		Assert.That(output, Is.Empty);
	}

	// The return shapes a debug build passes through DebugCheckpoint.Leave compile and keep their values, with every
	// return a step can stop at.
	[Test]
	public void ReturnShapes()
	{
		const string expected = "0 text,unset,,42,try,3,3,8,5,2,24,dyn,1 none 1,";
		Assert.That(RunScript(Fixture("returns"), "debugger_returns_normal", true, false), Is.EqualTo(expected));
		var steps = 0;
		var output = Debug("returns", ide =>
		{
			while ((string)ide.Command("step_into").Attribute("status") == "break")
				steps++;
		});
		Assert.That(output, Is.EqualTo(expected));
		Assert.That(steps, Is.GreaterThan(50));
	}

	[Test]
	public void StopWhileRunning()
	{
		var output = Debug("spin", ide =>
		{
			ide.Command("stderr -c 1");
			var run = ide.Send("run");
			ide.WaitForOutput("spinning");
			var stop = ide.Command("stop");
			Assert.That(((string)stop.Attribute("command"), (string)stop.Attribute("status")), Is.EqualTo(("stop", "stopped")));
			Assert.That((string)ide.Response(run).Attribute("status"), Is.EqualTo("stopped"));
		});
		Assert.That(output, Is.Empty);
	}

	[Test]
	public void DetachWhileStopped()
	{
		var output = Debug("session", ide =>
		{
			ide.Command("step_into");
			var detached = ide.Command("detach");
			Assert.That(((string)detached.Attribute("command"), (string)detached.Attribute("status")), Is.EqualTo(("detach", "stopped")));
			Assert.That(ide.ReadToEnd(), Is.True, "the engine left the connection open");
		});
		Assert.That(output, Is.EqualTo("6 6 "));
	}

	[Test]
	public void IncludedFileAndStatics()
	{
		var output = Debug("include", ide =>
		{
			var library = Fixture("include_lib");
			ide.Command($"breakpoint_set -t line -f {VsCodeUri(library)} -n 6");
			var counts = new List<string>();

			while ((string)ide.Command("run").Attribute("status") == "break")
			{
				var frame = ide.Command("stack_get -d 0").Element("stack");
				Assert.That(Dbgp.PathFromUri((string)frame.Attribute("filename")), Is.EqualTo(library).IgnoreCase);
				Assert.That(((string)frame.Attribute("where"), (string)frame.Attribute("lineno")), Is.EqualTo(("Counted()", "6")));
				var local = ide.Command("context_get -c 0").Element("property");
				Assert.That((string)local.Attribute("facet"), Is.EqualTo("Static"));
				counts.Add(ide.Variable("calls").Value);
			}

			Assert.That(counts, Is.EqualTo(new[] { "0", "1" }));
		});
		Assert.That(output, Is.EqualTo("2"));
	}

	// Every function's scope under a debugger lists what its module's { * } imports supply, of a script module and of a
	// custom AHK module alike.
	[Test]
	public void WildcardImports()
	{
		var output = Debug("wildcard", ide =>
		{
			ide.Command($"breakpoint_set -t line -f {VsCodeUri(Fixture("wildcard"))} -n 7");
			ide.Command("run");
			Assert.That(ide.Stack(), Is.EqualTo(new[] { "Show():7", "Auto-execute thread:9" }));
			ide.Command("run");
		});
		Assert.That(output, Is.EqualTo("6!"));
	}

	[Test]
	public void RuntimeImportLocationsAndVariables()
	{
		var output = Debug("import", ide =>
		{
			var imported = Fixture("imported");
			var reached = false;
			for (var steps = 0; steps < 20 && (string)ide.Command("step_into").Attribute("status") == "break"; steps++)
			{
				var frame = ide.Command("stack_get -d 0").Element("stack");
				if (Dbgp.PathFromUri((string)frame.Attribute("filename")) != imported) continue;
				Assert.That((int)frame.Attribute("lineno"), Is.EqualTo(4));
				reached = true;
				break;
			}
			Assert.That(reached, Is.True, "the runtime import must have checkpoints and globally indexed source locations");
			ide.Command("step_over");
			ide.Command($"breakpoint_set -t line -f {VsCodeUri(imported)} -n 7");
			ide.Command("run");
			var stopped = ide.Command("stack_get -d 0").Element("stack");
			Assert.That(Dbgp.PathFromUri((string)stopped.Attribute("filename")), Is.EqualTo(imported));
			Assert.That((int)stopped.Attribute("lineno"), Is.EqualTo(7));
			Assert.That(ide.Variable("count", context: 1).Value, Is.EqualTo("40"));
			Assert.That(ide.Set("count", "integer", "41", context: 1), Is.True);
			var source = ide.Command($"source -f {VsCodeUri(imported)}");
			Assert.That(Encoding.UTF8.GetString(Convert.FromBase64String(source.Value)), Does.Contain("count := 40"));
			ide.Command("run");
		});
		Assert.That(output, Is.EqualTo("43"));
	}

	[Test]
	public void CommandLine()
	{
		var script = Fixture("session");
		var command = Runner.Parse(["/Debug=127.0.0.1:9002", "/ErrorStdOut", script]);
		Assert.That((command.Kind, command.DebugAddress, command.CreateCompileRequest().DebugInstrumentation),
			Is.EqualTo((CliCommandKind.RunSource, "127.0.0.1:9002", true)));
		Assert.That(Runner.Parse(["--debug", script]).DebugAddress, Is.EqualTo(""));
		Assert.That(Runner.Parse([script]).CreateCompileRequest().DebugInstrumentation, Is.False);
		Assert.That(Runner.Parse(["/Debug=ide:port", script]).Kind, Is.EqualTo(CliCommandKind.Error));
		Assert.That(Runner.Parse(["/Debug", "--compile", script]).Kind, Is.EqualTo(CliCommandKind.Error));
		Assert.That(Runner.Parse(["/Debug", "--validate-syntax", script]).Kind, Is.EqualTo(CliCommandKind.Error));
		Assert.That(Runner.Parse(["/Debug", Path.ChangeExtension(script, ".cks")]).Kind, Is.EqualTo(CliCommandKind.Error));
		var attach = Runner.Parse(["--attach=127.0.0.1:9003", "My window ahk_exe Keysharp.exe"]);
		Assert.That((attach.Kind, attach.DebugAddress, attach.AttachTarget),
			Is.EqualTo((CliCommandKind.Attach, "127.0.0.1:9003", "My window ahk_exe Keysharp.exe")));
		Assert.That(Runner.Parse(["--attach", "1234"]).DebugAddress, Is.EqualTo(""));
		Assert.That(Runner.Parse(["--attach"]).Kind, Is.EqualTo(CliCommandKind.Error));
		Assert.That(Runner.Parse(["--attach", "1234", "extra"]).Kind, Is.EqualTo(CliCommandKind.Error));
		Assert.That(Runner.Parse(["--attach=ide:port", "1234"]).Kind, Is.EqualTo(CliCommandKind.Error));
	}

	[Test]
	public void StopWhileStopped()
	{
		var output = Debug("session", ide =>
		{
			ide.Command("step_into");
			var stop = ide.Command("stop");
			Assert.That(((string)stop.Attribute("command"), (string)stop.Attribute("status")), Is.EqualTo(("stop", "stopped")));
			Assert.That(ide.ReadToEnd(), Is.True, "the engine left the connection open");
		});
		Assert.That(output, Is.Empty);
	}

	[Test]
	public void DisconnectWhileStopped()
	{
		var output = Debug("session", ide =>
		{
			ide.Command("step_into");
			ide.Command("step_into");
			ide.Close();
		});
		Assert.That(output, Is.EqualTo("6 6 "));
	}

	[TestCase(false), TestCase(true)]
	public void InvalidXmlIdentifiersDisconnect(bool invalidId)
	{
		var output = Debug("session", ide =>
		{
			ide.Send(invalidId ? "status -i \"\u0001\"" : "bad\u0001command");
			Assert.That(ide.ReadToEnd(), Is.True);
		});
		Assert.That(output, Is.EqualTo("6 6 "));
	}

	// A script started with /Debug whose IDE was not listening runs on, and --attach connects it later: by PID, and once
	// that session ends, by a WinTitle its window matches.
	[Test]
	public void AttachToRunningScript()
	{
		if (OperatingSystem.IsMacOS())
			Assert.Ignore("The debugger has not been verified on macOS.");

		var unused = new TcpListener(IPAddress.Loopback, 0);
		unused.Start();
		var closedAddress = "127.0.0.1:" + ((IPEndPoint)unused.LocalEndpoint).Port;
		unused.Stop();
		var pid = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
		Exception failure = null;
		var task = Task.Run(() =>
		{
			try
			{
				using (var ide = new Ide())
				{
					var deadline = DateTime.UtcNow.AddMilliseconds(TimeoutMs);

					// The script answers once its endpoint is up.
					while (ScriptEndpoint.QueryAsync(Environment.ProcessId).Result == null)
					{
						Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "the script did not start");
						Thread.Sleep(50);
					}

					Assert.That(DebugSession.RequestAttach(pid, "127.0.0.1:" + ide.Port), Is.EqualTo(0));
					ide.Accept();
					Assert.That((string)ide.Init.Attribute("appid"), Is.EqualTo("Keysharp"));
					Assert.That((string)ide.Command("status").Attribute("status"), Is.EqualTo("break"));
					Assert.That(DebugSession.RequestAttach(pid, closedAddress), Is.EqualTo(1), "a second debugger was let in");
					ide.Command($"breakpoint_set -t line -f {VsCodeUri(Fixture("attach"))} -n 15");
					Assert.That((string)ide.Command("run").Attribute("status"), Is.EqualTo("break"));
					Assert.That(ide.Stack()[0], Is.EqualTo("Tick():15"));
					Assert.That((string)ide.Command("detach").Attribute("status"), Is.EqualTo("stopped"));
					Assert.That(ide.ReadToEnd(), Is.True, "the engine left the connection open");
				}

				using (var ide = new Ide())
				{
					var target = OperatingSystem.IsWindows() ? "Keysharp attach fixture" : pid;
					Assert.That(DebugSession.RequestAttach(target, "127.0.0.1:" + ide.Port), Is.EqualTo(0));
					ide.Accept();
					Assert.That((string)ide.Command("status").Attribute("status"), Is.EqualTo("break"));
					Assert.That((string)ide.Command("stop").Attribute("status"), Is.EqualTo("stopped"));
				}
			}
			catch (Exception ex)
			{
				failure = ex;
			}
		});
		_ = RunScript(Fixture("attach"), "debugger_attach", true, debugInstrumentation: true, debugAddress: closedAddress);

		Assert.That(task.Wait(TimeoutMs), Is.True, "the IDE conversation did not finish");

		if (failure != null)
			ExceptionDispatchInfo.Throw(failure);

		Assert.That(DebugSession.RequestAttach(pid, closedAddress), Is.EqualTo(1), "an ended script took a debugger");
	}

	// ---- harness ----

	private string Fixture(string name) => Path.GetFullPath(Path.Combine(path, "Debugger", name + ".ahk"));

	// The form VS Code sends: lowercase drive with its colon percent-encoded.
	private static string VsCodeUri(string file) => OperatingSystem.IsWindows()
		? "file:///" + char.ToLowerInvariant(file[0]) + "%3A" + Uri.EscapeDataString(file[2..]).Replace("%5C", "/")
		: "file://" + Uri.EscapeDataString(file).Replace("%2F", "/");

	private static int ErrorCode(XElement response) => (int?)response.Element("error")?.Attribute("code") ?? 0;

	private string Debug(string fixture, Action<Ide> conversation)
	{
		if (OperatingSystem.IsMacOS())
			Assert.Ignore("The debugger has not been verified on macOS.");

		using var ide = new Ide();
		Exception failure = null;
		var task = Task.Run(() =>
		{
			try
			{
				ide.Accept();
				conversation(ide);
			}
			catch (Exception ex)
			{
				failure = ex;
				// The script is released, as for any IDE that goes away, so the run below ends.
				ide.Close();
			}
		});
		var output = RunScript(Fixture(fixture), "debugger_" + fixture, true, debugInstrumentation: true, debugAddress: "127.0.0.1:" + ide.Port);

		Assert.That(task.Wait(TimeoutMs), Is.True, "the IDE conversation did not finish");

		if (failure != null)
		{
			TestContext.Out.WriteLine(output);
			ExceptionDispatchInfo.Throw(failure);
		}

		return output;
	}

	/// <summary>The IDE side of a session: a loopback listener the engine connects to, and its framed packets.</summary>
	private sealed class Ide : IDisposable
	{
		private readonly TcpListener listener = new(IPAddress.Loopback, 0);
		private readonly List<XElement> unread = [];
		private readonly List<string> output = [];
		private TcpClient client;
		private NetworkStream stream;
		private int transaction;

		internal Ide() => listener.Start();

		internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
		internal XElement Init { get; private set; }

		internal void Accept()
		{
			var accepting = listener.AcceptTcpClientAsync();
			if (!accepting.Wait(TimeoutMs))
				throw new TimeoutException("The script did not connect.");
			client = accepting.Result;
			stream = client.GetStream();
			stream.ReadTimeout = TimeoutMs;
			Init = Read();
		}

		internal string Send(string command, string data = null)
		{
			var id = (++transaction).ToString(CultureInfo.InvariantCulture);
			var space = command.IndexOf(' ');
			var line = (space < 0 ? command + " -i " + id : command[..space] + " -i " + id + command[space..])
				+ (data == null ? "" : " -- " + Convert.ToBase64String(Encoding.UTF8.GetBytes(data)));
			var bytes = Encoding.UTF8.GetBytes(line + "\0");
			stream.Write(bytes, 0, bytes.Length);
			return id;
		}

		internal XElement Command(string command, string data = null) => Response(Send(command, data));

		internal XElement Response(string id)
		{
			while (true)
			{
				var found = unread.FirstOrDefault(packet => (string)packet.Attribute("transaction_id") == id);
				if (found != null)
				{
					_ = unread.Remove(found);
					return found;
				}
				unread.Add(Read() ?? throw new IOException($"The engine closed the connection before answering {id}."));
			}
		}

		internal XElement NextResponse()
		{
			if (unread.Count == 0)
				unread.Add(Read() ?? throw new IOException("The engine closed the connection."));
			var first = unread[0];
			unread.RemoveAt(0);
			return first;
		}

		// Frames innermost first, as "where:line".
		internal string[] Stack() => [.. Command("stack_get").Elements("stack").Select(frame => (string)frame.Attribute("where") + ":" + (string)frame.Attribute("lineno"))];

		internal XElement Property(string name, string extra = "") => Command($"property_get -n {name} -c 0 {extra}".TrimEnd()).Element("property");

		internal (string Type, string Value, int Size) Variable(string name, int context = 0)
		{
			var property = Command($"property_get -n {name} -c {context}").Element("property");
			return ((string)property.Attribute("type"), Decode(property), (int)property.Attribute("size"));
		}

		internal bool Set(string name, string type, string data, int context = 0) =>
			(string)Command($"property_set -n {name} -c {context} -t {type}", data).Attribute("success") == "1";

		internal Dictionary<string, string> Locals(int depth = 0) =>
			Command($"context_get -c 0 -d {depth}").Elements("property").ToDictionary(p => (string)p.Attribute("name"), Decode);

		private static string Decode(XElement property) => Encoding.UTF8.GetString(Convert.FromBase64String(property.Value));

		// True once the engine closes the connection.
		internal bool ReadToEnd()
		{
			try
			{
				while (Read() != null) { }
				return true;
			}
			catch (IOException)
			{
				return false;
			}
		}

		// The next response or init packet; the stream packets before it are kept as output.
		private XElement Read()
		{
			while (ReadPacket() is { } packet)
				if (!TakeStream(packet))
					return packet;

			return null;
		}

		// Waits for OutputDebug text the script streams, which it sends on reaching the point a test acts at.
		internal void WaitForOutput(string text)
		{
			while (!output.Contains(text))
				if (ReadPacket() is not { } packet)
					throw new IOException($"The engine closed the connection before the script wrote {text}.");
				else if (!TakeStream(packet))
					unread.Add(packet);
		}

		private bool TakeStream(XElement packet)
		{
			if (packet.Name.LocalName != "stream")
				return false;

			output.Add(Encoding.UTF8.GetString(Convert.FromBase64String(packet.Value)));
			return true;
		}

		private XElement ReadPacket()
		{
			var length = new StringBuilder();
			int b;
			while ((b = stream.ReadByte()) > 0)
				_ = length.Append((char)b);
			if (b < 0)
				return null;
			var body = new byte[int.Parse(length.ToString()) + 1];
			for (var read = 0; read < body.Length;)
			{
				var n = stream.Read(body, read, body.Length - read);
				if (n <= 0)
					return null;
				read += n;
			}
			return XDocument.Parse(Encoding.UTF8.GetString(body, 0, body.Length - 1)).Root;
		}

		internal void Close() => client?.Close();

		public void Dispose()
		{
			client?.Dispose();
			listener.Stop();
		}
	}
}

/// <summary>DBGp framing, argument parsing, file URIs and property names, which no script can reach deterministically.</summary>
[TestFixture, Category("Internal"), Category("Curated")]
public class DebuggerProtocolTests
{
	[Test]
	public void CommandParsing()
	{
		var command = DbgpCommand.Parse("breakpoint_set -i 7 -t line -f file:///c%3A/a%20b/x.ahk -n 3");
		Assert.That((command.Name, command.TransactionId, command.Arg('t'), command.Arg('f'), command.Arg('n'), command.Malformed),
			Is.EqualTo(("breakpoint_set", "7", "line", "file:///c%3A/a%20b/x.ahk", "3", false)));
		Assert.That(DbgpCommand.Parse("property_get -i 1 -n \"a \\\"b\\\"\" -d 0").Arg('n'), Is.EqualTo("a \"b\""));
		Assert.That(DbgpCommand.Parse("source -i 2 -f C:\\a b\\c.ahk -b 1").Arg('f'), Is.EqualTo("C:\\a b\\c.ahk"));
		Assert.That(DbgpCommand.Parse("property_set -i 3 -n A_DebuggerName -c 1 -- " + Convert.ToBase64String(Encoding.UTF8.GetBytes("Testé "))).Data, Is.EqualTo("Testé "));
		Assert.That(DbgpCommand.Parse("status -i 4 -- %%%").Malformed, Is.True);
		Assert.That(DbgpCommand.Parse("status x -i 5").Malformed, Is.True);
		// An unquoted value runs to the next " -", as AutoHotkey reads it.
		Assert.That(DbgpCommand.Parse("status -i 5 x").TransactionId, Is.EqualTo("5 x"));
	}

	[Test]
	public void PacketFraming()
	{
		var packet = Dbgp.Frame("<a b=\"é\"/>");
		var nul = System.Array.IndexOf(packet, (byte)0);
		var length = int.Parse(Encoding.ASCII.GetString(packet, 0, nul));
		Assert.That(length, Is.EqualTo(Encoding.UTF8.GetByteCount(Dbgp.XmlDeclaration + "<a b=\"é\"/>")));
		Assert.That(packet.Length, Is.EqualTo(nul + 1 + length + 1));
		Assert.That(packet[^1], Is.EqualTo((byte)0));
		Assert.That(Dbgp.Escape("<a & \"b\">"), Is.EqualTo("&lt;a &amp; &quot;b&quot;&gt;"));
		const string text = "<&>\"' é 😀";
		Assert.That((string)XElement.Parse("<v a=\"" + Dbgp.Escape(text) + "\"/>").Attribute("a"), Is.EqualTo(text));
		Assert.That(() => Dbgp.Escape("\u0001"), Throws.TypeOf<System.Xml.XmlException>());
		Assert.That(() => Dbgp.Escape("\ud800"), Throws.TypeOf<System.Xml.XmlException>());
	}

	[Test]
	public void FileUris()
	{
		var path = OperatingSystem.IsWindows() ? @"C:\some dir\é 😀 (1).ahk" : "/some dir/é 😀 (1).ahk";
		Assert.That(Dbgp.PathFromUri(Dbgp.FileUri(path)), Is.EqualTo(path));
		Assert.That(Dbgp.FileUri(path), Does.Not.Contain(" ").And.StartWith("file:///"));
		if (OperatingSystem.IsWindows())
		{
			Assert.That(Dbgp.PathFromUri("file:///c%3A/Users/x/a%20b.ahk"), Is.EqualTo(@"c:\Users\x\a b.ahk"));
			Assert.That(Dbgp.PathFromUri("file:///C:/x 😀.ahk"), Is.EqualTo(@"C:\x 😀.ahk"));
			Assert.That(Dbgp.PathFromUri("file://server/share/a%20b.ahk"), Is.EqualTo(@"\\server\share\a b.ahk"));
		}
	}

	[Test]
	public void FileUriReservedCharacters()
	{
		var path = Path.Combine(Path.GetTempPath(), "debug %20 # é 😀 (1).ahk");
		var uri = Dbgp.FileUri(path);
		Assert.That(uri, Does.Contain("%2520").And.Contain("%23"));
		Assert.That(Dbgp.PathFromUri(uri), Is.EqualTo(path));
		Assert.That(Dbgp.PathFromUri(path), Is.EqualTo(path));
		Assert.That(Dbgp.PathFromUri("dbgp:virtual-source"), Is.EqualTo("dbgp:virtual-source"));
		Assert.That(Dbgp.PathFromUri(Dbgp.FileUri("relative %20.ahk")), Is.EqualTo(Path.GetFullPath("relative %20.ahk")));
		if (OperatingSystem.IsWindows())
		{
			const string unc = @"\\server\share\debug %20 #.ahk";
			Assert.That(Dbgp.PathFromUri(Dbgp.FileUri(unc)), Is.EqualTo(unc));
			Assert.That(Dbgp.PathFromUri(unc), Is.EqualTo(unc));
		}
		else
		{
			path = Path.Combine(Path.GetTempPath(), "debug \\ name?.ahk");
			Assert.That(Dbgp.PathFromUri(Dbgp.FileUri(path)), Is.EqualTo(path));
			Assert.That(Dbgp.PathFromUri("file://server/share/debug%2520.ahk"), Is.EqualTo(@"\\server\share\debug%20.ahk"));
		}
	}

	[Test]
	public void PropertyNames()
	{
		Assert.That(PropertyPath.TryParse("m[\"say \"\"hi\"\"\"][1].x", out var root, out var steps), Is.True);
		Assert.That(root, Is.EqualTo("m"));
		Assert.That(steps.Count, Is.EqualTo(3));
		Assert.That((steps[0], steps[1]), Is.EqualTo(("say \"hi\"", (object)1L)));
		Assert.That(PropertyPath.TryParse("a[\"unclosed", out _, out _), Is.False);
		Assert.That(PropertyPath.TryParse("a.<base>", out _, out _), Is.True);
		Assert.That(PropertyPath.TryParse("map[\"\"][\"a]b\\c\"][-2][1.5]", out root, out steps), Is.True);
		Assert.That(root, Is.EqualTo("map"));
		Assert.That(steps, Is.EqualTo(new object[] { "", "a]b\\c", -2L, 1.5 }));
		foreach (var invalid in new[] { "", ".a", "a.", "a..b", "a[]", "a[1", "a[\"x\"]tail", "a[\"x\" ]" })
			Assert.That(PropertyPath.TryParse(invalid, out _, out _), Is.False, invalid);
	}

	[Test]
	public void DebugAddresses()
	{
		Assert.That(DebugSession.TryParseAddress("", out var host, out var port) && (host, port) == ("localhost", 9000), Is.True);
		Assert.That(DebugSession.TryParseAddress("127.0.0.1:9002", out host, out port) && (host, port) == ("127.0.0.1", 9002), Is.True);
		Assert.That(DebugSession.TryParseAddress("[::1]:9100", out host, out port) && (host, port) == ("::1", 9100), Is.True);
		Assert.That(DebugSession.TryParseAddress("ide", out host, out port) && (host, port) == ("ide", 9000), Is.True);
		Assert.That(DebugSession.TryParseAddress("ide:port", out _, out _), Is.False);
		Assert.That(DebugSession.TryParseAddress("ide:70000", out _, out _), Is.False);
		Assert.That(DebugSession.TryParseAddress(":9001", out host, out port) && (host, port) == ("localhost", 9001), Is.True);
		Assert.That(DebugSession.TryParseAddress("ide:", out host, out port) && (host, port) == ("ide", 9000), Is.True);
		Assert.That(DebugSession.TryParseAddress("[::1]", out host, out port) && (host, port) == ("::1", 9000), Is.True);
		foreach (var invalid in new[] { "ide:0", "[::1", "[::1]bad", "ide:+9000", "ide/path", "ide/", "@ide", "user@ide", "ide?x", "ide#x", @"ide\path" })
			Assert.That(DebugSession.TryParseAddress(invalid, out _, out _), Is.False, invalid);
	}
}
