// Lowered by Keysharp 0.0.0.19. Edits to this file change the program.
// Source: main.ahk
namespace Keysharp.CompiledMain
{
	using KS_Program = global::Keysharp.CompiledMain.Program;
	using KS_Module_Lib = global::Keysharp.CompiledMain.Program.Module_lib;
	using KS_Module_Extra = global::Keysharp.CompiledMain.Program.Module_main;

	partial class Program
	{
		[global::Keysharp.Runtime.CompatibilityMode("2.0.0")]
		public class Module_main : global::Keysharp.Runtime.Module
		{
			static Module_main()
			{
				global::Keysharp.Runtime.Script.ModuleReady(typeof(KS_Module_Extra));
			}

			private static readonly object @type = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)global::Keysharp.Builtins.Types.Type);
			private static readonly object format = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)global::Keysharp.Builtins.Strings.Format);
			private static readonly object regexmatch = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)global::Keysharp.Builtins.RegEx.RegExMatch);
			private static readonly object sort = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)global::Keysharp.Builtins.Strings.Sort);
			private static readonly object strreplace = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)global::Keysharp.Builtins.Strings.StrReplace);
			private static readonly object fileappend = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)global::Keysharp.Builtins.Files.FileAppend);
			[global::Keysharp.Runtime.UserDeclaredName("Lib")]
			[global::Keysharp.Runtime.ModuleIdentity]
			public static readonly object lib = global::Keysharp.Builtins.Misc.ModuleObject(typeof(KS_Module_Lib));
			[global::Keysharp.Runtime.UserDeclaredName("Extra")]
			[global::Keysharp.Runtime.ModuleIdentity]
			public static readonly object extra = global::Keysharp.Builtins.Misc.ModuleObject(typeof(KS_Module_Extra.Extra));
			[global::Keysharp.Runtime.UserDeclaredName("Out")]
			public static object @out = null;
			[global::Keysharp.Runtime.UserDeclaredName("Nums")]
			public static object nums = null;
			[global::Keysharp.Runtime.UserDeclaredName("First")]
			public static object first = null;
			[global::Keysharp.Runtime.UserDeclaredName("Second")]
			public static object second = null;
			[global::Keysharp.Runtime.UserDeclaredName("Next")]
			public static object next = null;
			[global::Keysharp.Runtime.UserDeclaredName("Pairs")]
			public static object pairs = null;
			[global::Keysharp.Runtime.UserDeclaredName("Key")]
			public static object key = null;
			[global::Keysharp.Runtime.UserDeclaredName("Value")]
			public static object value = null;
			[global::Keysharp.Runtime.UserDeclaredName("Found")]
			public static object found = null;
			[global::Keysharp.Runtime.UserDeclaredName("Trail")]
			public static object trail = null;
			[global::Keysharp.Runtime.UserDeclaredName("Problem")]
			public static object problem = null;
			[global::Keysharp.Runtime.UserDeclaredName("Sum")]
			public static object sum = null;
			[global::Keysharp.Runtime.UserDeclaredName("Text")]
			public static object text = null;
			[global::Keysharp.Runtime.UserDeclaredName("Item")]
			public static object item = null;
			[global::Keysharp.Runtime.UserDeclaredName("Bag")]
			public static object bag => global::Keysharp.Runtime.Script.ReadClass(typeof(Bag));

			[global::Keysharp.Runtime.UserDeclaredName("Counter")]
			public static readonly object counter = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)FN_Counter);
			[global::Keysharp.Runtime.UserDeclaredName("Tick")]
			public static readonly object tick = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)FN_Tick);
			[global::Keysharp.Runtime.UserDeclaredName("Grade")]
			public static readonly object grade = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)FN_Grade);
			public static object SL_7_FN_Tick_ticks = null;
			private static volatile bool SL_7_FN_Tick_KS_init1;
			private static readonly object map = global::Keysharp.Runtime.Script.ReadClass(typeof(global::Keysharp.Builtins.Map));
			public static object StartupSection()
			{
				global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
				KS_frame.Location = KS_Sites.Base + 0;
				global::Keysharp.Runtime.Script.InvokeOrNull(fileappend, null, "startup-main,", "*");
				return "";
			}

			[global::Keysharp.Runtime.UserDeclaredName("Counter")]
			public static object FN_Counter()
			{
				global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
				object Calls = null;
				try
				{
					KS_frame.Location = KS_Sites.Base + 8;
					Calls = 0L;
					KS_frame.Location = KS_Sites.Base + 10;
					return global::Keysharp.Builtins.Functions.Closure((global::System.Delegate)FN_KS_AnonLambda_1);
				}
				finally
				{
					global::System.GC.KeepAlive(Calls);
				}

				[global::Keysharp.Runtime.UserDeclaredName("")]
				[global::Keysharp.Runtime.CompatibilityMode("2.0.0")]
				object FN_KS_AnonLambda_1()
				{
					global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
					KS_frame.Location = KS_Sites.Base + 9;
					return (Calls = global::Keysharp.Runtime.Script.Increment(Calls));
				}
			}

			[global::Keysharp.Runtime.UserDeclaredName("Tick")]
			public static object FN_Tick()
			{
				global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
				KS_frame.Location = KS_Sites.Base + 14;
				if (!SL_7_FN_Tick_KS_init1)
				{
					SL_7_FN_Tick_ticks = 0L;
					SL_7_FN_Tick_KS_init1 = true;
				}

				KS_frame.Location = KS_Sites.Base + 15;
				return (SL_7_FN_Tick_ticks = global::Keysharp.Runtime.Script.Increment(SL_7_FN_Tick_ticks));
			}

			[global::Keysharp.Runtime.UserDeclaredName("Grade")]
			public static object FN_Grade(object Score)
			{
				global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
				try
				{
					KS_frame.Location = KS_Sites.Base + 29;
					switch (true)
					{
						case true when (KS_frame.Location = KS_Sites.Base + 25) >= global::System.Int32.MinValue && global::Keysharp.Runtime.Script.IfTest(global::Keysharp.Runtime.Script.GreaterThanOrEqual(Score, 90L)):
							KS_frame.Location = KS_Sites.Base + 24;
							return "A";
						case true when (KS_frame.Location = KS_Sites.Base + 27) >= global::System.Int32.MinValue && global::Keysharp.Runtime.Script.IfTest(global::Keysharp.Runtime.Script.GreaterThanOrEqual(Score, 80L)):
							KS_frame.Location = KS_Sites.Base + 26;
							return "B";
						default:
							KS_frame.Location = KS_Sites.Base + 28;
							return "C";
					}
				}
				finally
				{
					global::System.GC.KeepAlive(Score);
				}
			}

			public class Bag : global::Keysharp.Builtins.KeysharpObject
			{
				[global::Keysharp.Runtime.UserDeclaredName("__Get")]
				public static object __Get(object @this, object Name, object Params)
				{
					global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
					try
					{
						KS_frame.Location = KS_Sites.Base + 43;
						return global::Keysharp.Runtime.Script.Concat("get:", Name);
					}
					finally
					{
						global::Keysharp.Runtime.Lifetime.KeepAlive(@this, Name, Params);
					}
				}

				[global::Keysharp.Runtime.UserDeclaredName("__Call")]
				public static object __Call(object @this, object Name, object Params)
				{
					global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
					try
					{
						KS_frame.Location = KS_Sites.Base + 44;
						return global::Keysharp.Runtime.Script.Concat(global::Keysharp.Runtime.Script.Concat("call:", Name), global::Keysharp.Runtime.Script.GetPropertyValue(Params, "Length"));
					}
					finally
					{
						global::Keysharp.Runtime.Lifetime.KeepAlive(@this, Name, Params);
					}
				}
			}

			public static object RegisterDeclarations()
			{
				global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
				KS_Program.MainScript.ErrorStdOut = true;
				return "";
			}

			public static object AutoExecSection()
			{
				global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
				object KS_temp1 = null;
				object KS_temp2 = null;
				object KS_temp3 = null;
				KS_Program.MainScript.ErrorStdOut = true;
				KS_frame.Location = KS_Sites.Base + 1;
				global::Keysharp.Runtime.Script.InvokeOrNull(fileappend, null, "auto-main,", "*");
				KS_frame.Location = KS_Sites.Base + 2;
				@out = global::Keysharp.Builtins.Array.Literal();
				KS_frame.Location = KS_Sites.Base + 3;
				nums = global::Keysharp.Builtins.Array.Literal(3L);
				KS_frame.Location = KS_Sites.Base + 4;
				global::Keysharp.Runtime.Script.InvokeOrNull(@out, "Push", global::Keysharp.Runtime.Script.InvokeAs(global::Keysharp.Runtime.Script.ModuleValue(typeof(KS_Module_Lib), in KS_Module_Lib.@add), "Add", 1L, 2L), global::Keysharp.Runtime.Script.InvokeAs(global::Keysharp.Runtime.Script.ModuleValue(typeof(KS_Module_Lib), in KS_Module_Lib.@add), "Add", global::Keysharp.Runtime.Script.FlattenValues(nums)));
				KS_frame.Location = KS_Sites.Base + 5;
				global::Keysharp.Runtime.Script.MultiStatement(first = "a", second = "b");
				KS_frame.Location = KS_Sites.Base + 6;
				global::Keysharp.Runtime.Script.InvokeOrNull(global::Keysharp.Runtime.Script.ModuleValue(typeof(KS_Module_Lib), in KS_Module_Lib.swap), null, global::Keysharp.Builtins.Misc.MemberRef(typeof(KS_Module_Extra), "first", global::Keysharp.Runtime.ModuleBindingKind.Field), global::Keysharp.Builtins.Misc.MemberRef(typeof(KS_Module_Extra), "second", global::Keysharp.Runtime.ModuleBindingKind.Field));
				KS_frame.Location = KS_Sites.Base + 7;
				global::Keysharp.Runtime.Script.InvokeOrNull(@out, "Push", global::Keysharp.Runtime.Script.Concat(first, second), global::Keysharp.Runtime.Script.Invoke(global::Keysharp.Runtime.Script.Invoke(KS_Module_Lib.rect, null, 2L, 3L), "Describe"), global::Keysharp.Runtime.Script.Invoke(global::Keysharp.Runtime.Script.Invoke(KS_Module_Extra.lib, "Shape"), "Describe"), global::Keysharp.Runtime.Script.GetPropertyValue(global::Keysharp.Runtime.Script.GetPropertyValue(KS_Module_Extra.lib, "Shape"), "Count"));
				KS_frame.Location = KS_Sites.Base + 11;
				next = global::Keysharp.Runtime.Script.Invoke(counter, null);
				KS_frame.Location = KS_Sites.Base + 12;
				global::Keysharp.Runtime.Script.InvokeOrNull(next, null);
				KS_frame.Location = KS_Sites.Base + 13;
				global::Keysharp.Runtime.Script.InvokeOrNull(@out, "Push", global::Keysharp.Runtime.Script.InvokeAs(next, "Next"));
				KS_frame.Location = KS_Sites.Base + 16;
				global::Keysharp.Runtime.Script.InvokeOrNull(tick, null);
				KS_frame.Location = KS_Sites.Base + 17;
				global::Keysharp.Runtime.Script.InvokeOrNull(@out, "Push", global::Keysharp.Runtime.Script.Invoke(tick, null));
				KS_frame.Location = KS_Sites.Base + 18;
				pairs = "";
				KS_frame.Location = KS_Sites.Base + 20;
				{
					object KS_h1_0 = global::Keysharp.Runtime.Script.Invoke(map, null, "x", 1L, "y", 2L);
					global::Keysharp.Runtime.Loops.Push(global::Keysharp.Runtime.LoopType.Normal);
					KS_temp1 = key;
					key = null;
					KS_temp2 = value;
					value = null;
					try
					{
						var KS_e1 = global::Keysharp.Runtime.Loops.MakeEnumerable(KS_h1_0, global::Keysharp.Builtins.Misc.MemberRef(typeof(KS_Module_Extra), "key", global::Keysharp.Runtime.ModuleBindingKind.Field), global::Keysharp.Builtins.Misc.MemberRef(typeof(KS_Module_Extra), "value", global::Keysharp.Runtime.ModuleBindingKind.Field)).GetEnumerator();
						while (global::Keysharp.Runtime.Flow.IsTrueAndRunning(KS_e1.MoveNext()))
						{
							global::Keysharp.Runtime.Loops.Inc();
							KS_frame.Location = KS_Sites.Base + 19;
							pairs = global::Keysharp.Runtime.Script.Concat(pairs, global::Keysharp.Runtime.Script.Concat(key, value));
							KS_frame.Location = KS_Sites.Base + 20;
						}
					}
					finally
					{
						key = KS_temp1;
						value = KS_temp2;
						global::Keysharp.Runtime.Loops.Pop();
					}
				}

				KS_frame.Location = KS_Sites.Base + 21;
				global::Keysharp.Runtime.Script.InvokeOrNull(@out, "Push", pairs, global::Keysharp.Runtime.Script.Invoke(strreplace, null, global::Keysharp.Runtime.Script.Invoke(sort, null, "c\na\nb"), "\n", "+"));
				KS_frame.Location = KS_Sites.Base + 23;
				if (global::Keysharp.Runtime.Script.IfTest(global::Keysharp.Runtime.Script.Invoke(regexmatch, null, "key=42", "(\\w+)=(\\d+)", global::Keysharp.Builtins.Misc.MemberRef(typeof(KS_Module_Extra), "found", global::Keysharp.Runtime.ModuleBindingKind.Field))))
				{
					KS_frame.Location = KS_Sites.Base + 22;
					global::Keysharp.Runtime.Script.InvokeOrNull(@out, "Push", global::Keysharp.Runtime.Script.Concat(global::Keysharp.Runtime.Script.GetIndex(found, 1L), global::Keysharp.Runtime.Script.GetIndex(found, 2L)));
				}

				KS_frame.Location = KS_Sites.Base + 30;
				global::Keysharp.Runtime.Script.InvokeOrNull(@out, "Push", global::Keysharp.Runtime.Script.Concat(global::Keysharp.Runtime.Script.Concat(global::Keysharp.Runtime.Script.Invoke(grade, null, 95L), global::Keysharp.Runtime.Script.Invoke(grade, null, 85L)), global::Keysharp.Runtime.Script.Invoke(grade, null, 10L)));
				KS_frame.Location = KS_Sites.Base + 31;
				trail = "";
				KS_frame.Location = KS_Sites.Base + 35;
				try
				{
					try
					{
						using (global::Keysharp.Runtime.Flow.EnterTry())
						{
							KS_frame.Location = KS_Sites.Base + 32;
							global::Keysharp.Runtime.Script.InvokeOrNull(global::Keysharp.Runtime.Script.ModuleValue(typeof(KS_Module_Lib), in KS_Module_Lib.fail), null);
						}
					}
					catch (global::Keysharp.Builtins.KeysharpException KS_ex2)when (global::Keysharp.Runtime.Flow.MatchesCatch(KS_ex2.ThrownValue, typeof(global::Keysharp.Builtins.ValueError)))
					{
						using (global::Keysharp.Runtime.Flow.EnterCatch(KS_ex2))
						{
							problem = KS_ex2.ThrownValue;
							KS_frame.Location = KS_Sites.Base + 34;
							trail = global::Keysharp.Runtime.Script.Concat(trail, global::Keysharp.Runtime.Script.Concat(global::Keysharp.Runtime.Script.Concat(global::Keysharp.Runtime.Script.GetPropertyValue(problem, "Message"), "@"), global::Keysharp.Runtime.Script.GetPropertyValue(problem, "Line")));
						}
					}
					finally
					{
						KS_frame.Location = KS_Sites.Base + 33;
						trail = global::Keysharp.Runtime.Script.Concat(trail, "+finally");
					}
				}
				catch (global::Keysharp.Builtins.KeysharpException KS_ex3)
				{
					global::Keysharp.Runtime.Flow.ReportPassed(KS_ex3);
					throw;
				}

				KS_frame.Location = KS_Sites.Base + 36;
				global::Keysharp.Runtime.Script.InvokeOrNull(@out, "Push", trail);
				KS_frame.Location = KS_Sites.Base + 37;
				sum = 0L;
				KS_frame.Location = KS_Sites.Base + 41;
				{
					global::Keysharp.Runtime.Loops.Push(global::Keysharp.Runtime.LoopType.Normal);
					try
					{
						var KS_e4 = global::Keysharp.Runtime.Loops.Loop(10L).GetEnumerator();
						while (global::Keysharp.Runtime.Flow.IsTrueAndRunning(KS_e4.MoveNext()))
						{
							KS_frame.Location = KS_Sites.Base + 38;
							if (global::Keysharp.Runtime.Script.IfTest((global::Keysharp.Runtime.Script.ValueEquality(global::Keysharp.Builtins.Accessors.A_Index, 3L))))
							{
								goto KS_e4_next;
							}

							KS_frame.Location = KS_Sites.Base + 39;
							if (global::Keysharp.Runtime.Script.IfTest((global::Keysharp.Runtime.Script.GreaterThan(global::Keysharp.Builtins.Accessors.A_Index, 5L))))
							{
								goto KS_e4_end;
							}

							KS_frame.Location = KS_Sites.Base + 40;
							sum = global::Keysharp.Runtime.Script.Add(sum, global::Keysharp.Builtins.Accessors.A_Index);
							KS_e4_next:
								;
							KS_frame.Location = KS_Sites.Base + 41;
						}
					}
					finally
					{
						global::Keysharp.Runtime.Loops.Pop();
					}

					KS_e4_end:
						;
				}

				KS_frame.Location = KS_Sites.Base + 42;
				global::Keysharp.Runtime.Script.InvokeOrNull(@out, "Push", sum);
				KS_frame.Location = KS_Sites.Base + 45;
				global::Keysharp.Runtime.Script.MultiStatement(bag);
				KS_frame.Location = KS_Sites.Base + 46;
				global::Keysharp.Runtime.Script.InvokeOrNull(@out, "Push", global::Keysharp.Runtime.Script.GetPropertyValue(global::Keysharp.Runtime.Script.Invoke(bag, null), "Anything"), global::Keysharp.Runtime.Script.Invoke(global::Keysharp.Runtime.Script.Invoke(bag, null), "Do", 1L, 2L), global::Keysharp.Runtime.Script.Invoke(global::Keysharp.Runtime.Script.ModuleValue(typeof(KS_Module_Extra.Extra), in KS_Module_Extra.Extra.twice), null, 21L), global::Keysharp.Runtime.Script.Invoke(format, null, "{:.2f}", 3.14159), global::Keysharp.Runtime.Script.Invoke(@type, null, 1.5), (global::Keysharp.Runtime.Script.IfTest(global::Keysharp.Builtins.Accessors.A_IsCompiled) ? "compiled" : "source"));
				KS_frame.Location = KS_Sites.Base + 47;
				text = "";
				KS_frame.Location = KS_Sites.Base + 49;
				{
					object KS_h5_0 = @out;
					global::Keysharp.Runtime.Loops.Push(global::Keysharp.Runtime.LoopType.Normal);
					KS_temp3 = item;
					item = null;
					try
					{
						var KS_e5 = global::Keysharp.Runtime.Loops.MakeEnumerable(KS_h5_0, global::Keysharp.Builtins.Misc.MemberRef(typeof(KS_Module_Extra), "item", global::Keysharp.Runtime.ModuleBindingKind.Field)).GetEnumerator();
						while (global::Keysharp.Runtime.Flow.IsTrueAndRunning(KS_e5.MoveNext()))
						{
							global::Keysharp.Runtime.Loops.Inc();
							KS_frame.Location = KS_Sites.Base + 48;
							text = global::Keysharp.Runtime.Script.Concat(text, global::Keysharp.Runtime.Script.Concat(((global::Keysharp.Runtime.Script.IfTest(global::Keysharp.Runtime.Script.GreaterThan(global::Keysharp.Builtins.Accessors.A_Index, 1L)) ? "," : "")), item));
							KS_frame.Location = KS_Sites.Base + 49;
						}
					}
					finally
					{
						item = KS_temp3;
						global::Keysharp.Runtime.Loops.Pop();
					}
				}

				KS_frame.Location = KS_Sites.Base + 50;
				global::Keysharp.Runtime.Script.InvokeOrNull(fileappend, null, text, "*");
				return "";
			}

			[global::Keysharp.Runtime.CompatibilityMode("2.0.0")]
			public class Extra : global::Keysharp.Runtime.Module
			{
				static Extra()
				{
					global::Keysharp.Runtime.Script.ModuleReady(typeof(KS_Module_Extra.Extra));
				}

				[global::Keysharp.Runtime.UserDeclaredName("Twice")]
				public static readonly object twice = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)FN_Twice);
				[global::Keysharp.Runtime.UserDeclaredName("Twice")]
				public static object FN_Twice(object Number)
				{
					global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
					try
					{
						KS_frame.Location = KS_Sites.Base + 51;
						return global::Keysharp.Runtime.Script.Multiply(Number, 2L);
					}
					finally
					{
						global::System.GC.KeepAlive(Number);
					}
				}

				public static object AutoExecSection()
				{
					global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
					return "";
				}
			}

			internal static class KS_Operators
			{
				internal static readonly global::Keysharp.Runtime.OperatorDeclaration[] Declarations = new global::Keysharp.Runtime.OperatorDeclaration[]
				{
					new global::Keysharp.Runtime.OperatorDeclaration(typeof(KS_Module_Extra.Bag), null, null)
				};
			}

			private static class KS_Sites
			{
				internal static readonly int Base = KS_Program.SourceBase + 1;
			}
		}
	}
}
