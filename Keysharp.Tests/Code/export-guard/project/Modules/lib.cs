// Lowered by Keysharp 0.0.0.19. Edits to this file change the program.
// Source: lib.ahk
namespace Keysharp.CompiledMain
{
	using KS_Program = global::Keysharp.CompiledMain.Program;
	using KS_Module_0 = global::Keysharp.CompiledMain.Program.Module_lib;

	partial class Program
	{
		[global::Keysharp.Runtime.CompatibilityMode("2.0.0")]
		public class Module_lib : global::Keysharp.Runtime.Module
		{
			static Module_lib()
			{
				global::Keysharp.Runtime.Script.ModuleReady(typeof(KS_Module_0));
			}

			private static readonly object format = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)global::Keysharp.Builtins.Strings.Format);
			private static readonly object fileappend = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)global::Keysharp.Builtins.Files.FileAppend);
			[global::Keysharp.Runtime.UserDeclaredName("Total")]
			public static object total = null;
			[global::Keysharp.Runtime.UserDeclaredName("Shape")]
			public static object shape => global::Keysharp.Runtime.Script.ReadClass(typeof(Shape));

			[global::Keysharp.Runtime.UserDeclaredName("Rect")]
			public static object rect => global::Keysharp.Runtime.Script.ReadClass(typeof(Rect));

			[global::Keysharp.Runtime.UserDeclaredName("Add")]
			public static readonly object @add = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)FN_Add);
			[global::Keysharp.Runtime.UserDeclaredName("Swap")]
			public static readonly object swap = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)FN_Swap);
			[global::Keysharp.Runtime.UserDeclaredName("Fail")]
			public static readonly object fail = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)FN_Fail);
			private static readonly object valueerror = global::Keysharp.Runtime.Script.ReadClass(typeof(global::Keysharp.Builtins.ValueError));
			public static object StartupSection()
			{
				global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
				KS_frame.Location = KS_Sites.Base + 0;
				global::Keysharp.Runtime.Script.InvokeOrNull(fileappend, null, "startup-lib,", "*");
				return "";
			}

			[global::Keysharp.Runtime.UserDeclaredName("Add")]
			public static object FN_Add([global::Keysharp.Runtime.Variadic] object Values)
			{
				global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
				object KS_temp1 = null;
				var KS_box1 = new global::Keysharp.Builtins.VarRef(null);
				try
				{
					KS_frame.Location = KS_Sites.Base + 4;
					{
						object KS_h1_0 = Values;
						global::Keysharp.Runtime.Loops.Push(global::Keysharp.Runtime.LoopType.Normal);
						KS_temp1 = KS_box1.__Value;
						KS_box1.__Value = null;
						try
						{
							var KS_e1 = global::Keysharp.Runtime.Loops.MakeEnumerable(KS_h1_0, global::Keysharp.Builtins.Misc.MakeVarRef(KS_box1, "Value")).GetEnumerator();
							while (global::Keysharp.Runtime.Flow.IsTrueAndRunning(KS_e1.MoveNext()))
							{
								global::Keysharp.Runtime.Loops.Inc();
								KS_frame.Location = KS_Sites.Base + 3;
								total = global::Keysharp.Runtime.Script.Add(total, KS_box1.__Value);
								KS_frame.Location = KS_Sites.Base + 4;
							}
						}
						finally
						{
							KS_box1.__Value = KS_temp1;
							global::Keysharp.Runtime.Loops.Pop();
						}
					}

					KS_frame.Location = KS_Sites.Base + 5;
					return total;
				}
				finally
				{
					global::Keysharp.Runtime.Lifetime.KeepAlive(KS_box1, Values);
				}
			}

			[global::Keysharp.Runtime.UserDeclaredName("Swap")]
			public static object FN_Swap([global::Keysharp.Runtime.ByRef] object Left, [global::Keysharp.Runtime.ByRef] object Right)
			{
				global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
				object Held = null;
				try
				{
					KS_frame.Location = KS_Sites.Base + 6;
					global::Keysharp.Runtime.Script.MultiStatement(Held = global::Keysharp.Runtime.Script.GetPropertyValue(Left, "__Value"), global::Keysharp.Builtins.Refs.SetValue(Left, global::Keysharp.Runtime.Script.GetPropertyValue(Right, "__Value"), "Left"), global::Keysharp.Builtins.Refs.SetValue(Right, Held, "Right"));
					return "";
				}
				finally
				{
					global::Keysharp.Runtime.Lifetime.KeepAlive(Held, Left, Right);
				}
			}

			public class Shape : global::Keysharp.Builtins.KeysharpObject
			{
				[global::Keysharp.Runtime.UserDeclaredName("__New")]
				public static object __New(object @this, [global::System.Runtime.InteropServices.Optional][global::System.Runtime.InteropServices.DefaultParameterValue("shape")] object Name)
				{
					global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
					object KS_temp2 = null;
					object KS_temp3 = null;
					try
					{
						KS_frame.Location = KS_Sites.Base + 7;
						global::Keysharp.Runtime.Script.MultiStatement(KS_temp2 = shape, KS_temp3 = global::Keysharp.Runtime.Script.GetPropertyValue(KS_temp2, "Count"), global::Keysharp.Runtime.Script.SetPropertyValue(KS_temp2, "Count", global::Keysharp.Runtime.Script.Increment(KS_temp3)), KS_temp3);
						KS_frame.Location = KS_Sites.Base + 8;
						global::Keysharp.Runtime.Script.SetPropertyValue(@this, "Name", Name);
						return "";
					}
					finally
					{
						global::Keysharp.Runtime.Lifetime.KeepAlive(@this, Name);
					}
				}

				[global::Keysharp.Runtime.UserDeclaredName("Describe")]
				public static object Describe(object @this)
				{
					global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
					try
					{
						KS_frame.Location = KS_Sites.Base + 9;
						return global::Keysharp.Runtime.Script.InvokeOrNull(format, null, "{}:{}", global::Keysharp.Runtime.Script.GetPropertyValue(@this, "Name"), global::Keysharp.Runtime.Script.GetPropertyValue(@this, "Area"));
					}
					finally
					{
						global::System.GC.KeepAlive(@this);
					}
				}

				[global::Keysharp.Runtime.UserDeclaredName("Area")]
				public static object get_Area(object @this)
				{
					global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
					try
					{
						KS_frame.Location = KS_Sites.Base + 10;
						return 0L;
					}
					finally
					{
						global::System.GC.KeepAlive(@this);
					}
				}

				public static object static__Init(object @this)
				{
					global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
					KS_frame.Location = KS_Sites.Base + 11;
					global::Keysharp.Runtime.Script.SetPropertyValue(@this, "Count", 0L);
					return "";
				}
			}

			public class Rect : KS_Module_0.Shape
			{
				[global::Keysharp.Runtime.UserDeclaredName("__New")]
				public static object __New(object @this, object Width, object Height)
				{
					global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
					try
					{
						KS_frame.Location = KS_Sites.Base + 13;
						global::Keysharp.Runtime.Script.InvokeOrNull(global::Keysharp.Runtime.Script.Super(KS_Program.MainScript.Vars.Prototypes[typeof(KS_Module_0.Shape)], @this), "__New", "rect");
						KS_frame.Location = KS_Sites.Base + 14;
						global::Keysharp.Runtime.Script.MultiStatement(global::Keysharp.Runtime.Script.SetPropertyValue(@this, "Width", Width), global::Keysharp.Runtime.Script.SetPropertyValue(@this, "Height", Height));
						return "";
					}
					finally
					{
						global::Keysharp.Runtime.Lifetime.KeepAlive(@this, Width, Height);
					}
				}

				[global::Keysharp.Runtime.UserDeclaredName("Area")]
				public static object get_Area(object @this)
				{
					global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
					try
					{
						KS_frame.Location = KS_Sites.Base + 15;
						return global::Keysharp.Runtime.Script.Multiply(global::Keysharp.Runtime.Script.GetPropertyValue(@this, "Width"), global::Keysharp.Runtime.Script.GetPropertyValue(@this, "Height"));
					}
					finally
					{
						global::System.GC.KeepAlive(@this);
					}
				}
			}

			[global::Keysharp.Runtime.UserDeclaredName("Fail")]
			public static object FN_Fail()
			{
				global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
				KS_frame.Location = KS_Sites.Base + 17;
				throw global::Keysharp.Runtime.Flow.Throw(global::Keysharp.Runtime.Script.Invoke(valueerror, null, "lib failure"));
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
				KS_Program.MainScript.ErrorStdOut = true;
				KS_frame.Location = KS_Sites.Base + 1;
				global::Keysharp.Runtime.Script.InvokeOrNull(fileappend, null, "auto-lib,", "*");
				KS_frame.Location = KS_Sites.Base + 2;
				total = 0L;
				KS_frame.Location = KS_Sites.Base + 12;
				global::Keysharp.Runtime.Script.MultiStatement(shape);
				KS_frame.Location = KS_Sites.Base + 16;
				global::Keysharp.Runtime.Script.MultiStatement(rect);
				return "";
			}

			internal static class KS_Operators
			{
				internal static readonly global::Keysharp.Runtime.OperatorDeclaration[] Declarations = new global::Keysharp.Runtime.OperatorDeclaration[]
				{
					new global::Keysharp.Runtime.OperatorDeclaration(typeof(KS_Module_0.Shape), null, null),
					new global::Keysharp.Runtime.OperatorDeclaration(typeof(KS_Module_0.Rect), null, null)
				};
			}

			private static class KS_Sites
			{
				internal static readonly int Base = KS_Program.SourceBase + 53;
			}
		}
	}
}
