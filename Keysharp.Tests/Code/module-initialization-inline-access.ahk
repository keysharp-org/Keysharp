#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#SingleInstance Off
#Include <assert>
#Import Reader
#Import ReadTarget
#Import WriteTarget
#Import RefTarget
#Import FuncTarget
#Import FuncTarget { Read as ImportedRead }
#Import NameTarget
#Import Holder
#Import HeldTarget
#Import TypedHolder
#Import TypedTarget
#Import AutoReadTarget
#Import AutoWriteTarget
#Import AutoReadOnly
#Import IteratorTarget
#Import NativeValue
#Import NativeVoid
#Import NativeConditional
#Import ReadOnlyStruct
#Import PointerTarget
#Import VolatileReadTarget
#Import VolatileWriteTarget
#Import DeferredTarget
#Import NestedTarget
#Import ExpressionValueTarget
#Import ExpressionReadOnlyTarget
#Import ExpressionStorageTarget
#Import ExpressionInterpretedTarget
#Import ExpressionNaturalTarget
#Import ExpressionFieldTarget

AssertEq(Reader.NameOnly(), "value", A_LineNumber)
AssertEq(Reader.BodyTrace, "", A_LineNumber)
Identity := Reader.Identity()
Assert(InStr(Reader.BodyTrace, "|Holder|"), A_LineNumber)
Assert(InStr(Reader.BodyTrace, "|HeldTarget|"), A_LineNumber)
AssertEq(Identity, HeldTarget, A_LineNumber)
AssertEq(Holder.Held, HeldTarget, A_LineNumber)
HeldReference := Holder.__Ref("Held")
AssertEq(HeldReference.__Value, HeldTarget, A_LineNumber)
TypedBody := false
TypedIdentity := Reader.TypedIdentity()
Assert(InStr(Reader.BodyTrace, "|TypedTarget|"), A_LineNumber)
AssertEq(TypedIdentity, TypedTarget, A_LineNumber)
AssertEq(TypedBody, true, A_LineNumber)
Assert(!InStr(Reader.BodyTrace, "|ReadTarget|"), A_LineNumber)
AssertEq(Reader.ReadField(), 21, A_LineNumber)
Assert(InStr(Reader.BodyTrace, "|ReadTarget|"), A_LineNumber)
Reader.WriteField(9)
AssertEq(WriteTarget.Value, 9, A_LineNumber)
Reader.PassFieldReference()
AssertEq(RefTarget.Value, 6, A_LineNumber)
Function := Reader.ReadFunction()
Assert(InStr(Reader.BodyTrace, "|FuncTarget|"), A_LineNumber)
AssertEq(Function(), 13, A_LineNumber)
AssertEq(Reader.ReadFunctionReference(), Function, A_LineNumber)
AssertEq(Reader.ReadAuto(), 17, A_LineNumber)
Reader.WriteAuto(9)
AssertEq(AutoWriteTarget.Auto, 9, A_LineNumber)
ReadOnlyBody := false
AssertEq(Reader.ReadOnlyAuto(), "ready", A_LineNumber)
AssertEq(ReadOnlyBody, true, A_LineNumber)
Iterator := Reader.GetIterator()
Assert(InStr(Reader.BodyTrace, "|IteratorTarget|"), A_LineNumber)
AssertEq(Reader.IteratorMemberName(), "MemberName", A_LineNumber)
Assert(Reader.GetProcessId() > 0, A_LineNumber)
Assert(InStr(Reader.BodyTrace, "|NativeValue|"), A_LineNumber)
Reader.ReleaseNothing()
Assert(InStr(Reader.BodyTrace, "|NativeVoid|"), A_LineNumber)
Bytes := Buffer(4, 255)
NativeConditional.Clear(Bytes.Ptr, Bytes.Size)
AssertEq(NumGet(Bytes, "UInt"), 0, A_LineNumber)
Assert(InStr(Reader.BodyTrace, "|NativeConditional|"), A_LineNumber)
AssertEq(Reader.ReadConstructed(), 10, A_LineNumber)
AssertEq(Reader.PointerRoundTrip(), 33, A_LineNumber)
Assert(InStr(Reader.BodyTrace, "|PointerTarget|"), A_LineNumber)
AssertEq(Reader.ReadVolatile(), 21, A_LineNumber)
AssertEq(Reader.WriteVolatile(), 9, A_LineNumber)
AssertEq(Reader.ChangeVolatile(), 11, A_LineNumber)
Reader.ReferenceVolatile()
AssertEq(VolatileWriteTarget.Value, 13, A_LineNumber)
AssertEq(Reader.HasVolatileInstructions(), true, A_LineNumber)
AssertEq(Reader.DeferredRead(), 21, A_LineNumber)
AssertEq(Reader.NestedRead(), 21, A_LineNumber)
AssertEq(Reader.ExpressionReads(), true, A_LineNumber)
AssertEq(Reader.ExpressionStorage(), true, A_LineNumber)
AssertEq(Reader.ExpressionForms(), true, A_LineNumber)
FileAppend("pass", "*")

#Module Reader
#CSharp
using System.Linq;
using System.Linq.Expressions;
public static string BodyTrace = "";
public static object NameOnly() => nameof(NameTarget.value);
public static object ExpressionReads() {
    Expression<Func<object>> value = () => ExpressionValueTarget.value;
    Expression<Func<int>> readOnly = () => ExpressionReadOnlyTarget.Value.Count;
    if (BodyTrace.Contains("|ExpressionValueTarget|") || BodyTrace.Contains("|ExpressionReadOnlyTarget|")) return false;
    var getValue = value.Compile();
    var getReadOnly = readOnly.Compile();
    var query = from number in new[] { 1 }.AsQueryable() select ExpressionValueTarget.value;
    if (BodyTrace.Contains("|ExpressionValueTarget|") || BodyTrace.Contains("|ExpressionReadOnlyTarget|")) return false;
    return query.Single().Equals(21L) && getValue().Equals(21L) && getReadOnly() == 1
        && BodyTrace.Contains("|ExpressionValueTarget|") && BodyTrace.Contains("|ExpressionReadOnlyTarget|");
}
public static string ExpressionTrace = "";
private static int BeforeExpression(int value) { ExpressionTrace += "left,"; return value; }
private static int AfterExpression() { ExpressionTrace += "right,"; return 2; }
private static int ChangeExpression(int left, ref int value, int right) { ExpressionTrace += "call,"; return value += left + right; }
private static void SetExpression(out int value) => value = 17;
private static int ReadExpression(in int value) { ExpressionStorageTarget.Value++; return value; }
public static object ExpressionStorage() {
    Expression<Func<int, int>> change = number => ChangeExpression(BeforeExpression(number), ref ExpressionStorageTarget.Value, AfterExpression());
    Expression<Action> set = () => SetExpression(out ExpressionStorageTarget.Out);
    Expression<Action> mutate = () => ExpressionStorageTarget.Point.Offset(3, 4);
    Expression<Func<int>> read = () => ReadExpression(in ExpressionStorageTarget.Value);
    var runChange = change.Compile();
    var runSet = set.Compile();
    var runMutate = mutate.Compile();
    var runRead = read.Compile();
    if (BodyTrace.Contains("|ExpressionStorageTarget|") || change.Parameters[0].Name != "number") return false;
    if (runChange(3) != 10 || ExpressionTrace != "left,body,right,call,") return false;
    runSet();
    runMutate();
    return ExpressionStorageTarget.Out == 17 && ExpressionStorageTarget.Point.X == 5 && ExpressionStorageTarget.Point.Y == 4
        && runRead() == 11 && ExpressionStorageTarget.Value == 11;
}
public static object ExpressionForms() {
    Expression<Func<object>> interpreted = () => ExpressionInterpretedTarget.value;
    LambdaExpression natural = () => ExpressionNaturalTarget.value;
    LambdaExpression storage = (int step) => ExpressionNaturalTarget.Point.Offset(step, 0);
    ExpressionFieldTarget.Tree = () => 7;
    storage.Compile().DynamicInvoke(3);
    return interpreted.Compile(true)().Equals(21L) && ExpressionInterpretedTarget.value.Equals(21L)
        && natural.Compile().DynamicInvoke().Equals(21L) && ExpressionNaturalTarget.Point.X == 3
        && ExpressionFieldTarget.Tree.Compile()() == 7;
}
public static object Identity() => Holder.held;
public static object TypedIdentity() => TypedHolder.Identity;
public static object ReadField() => ReadTarget.value;
public static void WriteField(object value) => WriteTarget.value = value;
private static void AddOne(ref object value) => value = (long)value + 1;
public static void PassFieldReference() => AddOne(ref RefTarget.value);
public static object ReadFunction() => FuncTarget.read;
public static object ReadFunctionReference() {
    ref readonly object function = ref FuncTarget.read;
    return function;
}
public static object ReadAuto() => AutoReadTarget.Auto;
public static void WriteAuto(object value) => AutoWriteTarget.Auto = value;
public static object ReadOnlyAuto() => AutoReadOnly.Only;
public static object GetIterator() => IteratorTarget.Values();
public static object IteratorMemberName() {
    foreach (var name in IteratorTarget.MemberName()) return name;
    return "";
}
#if WINDOWS
public static long GetProcessId() => NativeValue.GetCurrentProcessId();
#else
public static long GetProcessId() => NativeValue.getpid();
#endif
public static void ReleaseNothing() => NativeVoid.Release(System.IntPtr.Zero);
public static long ReadConstructed() => ReadOnlyStruct.Point.X + ReadOnlyStruct.First + ReadOnlyStruct.Second + ReadOnlyStruct.Count;
public static unsafe long PointerRoundTrip() {
    int number = 7;
    PointerTarget.Pointer = &number;
    ref int* reference = ref PointerTarget.Pointer;
    PointerTarget.VolatilePointer = &number;
    var result = *reference + *PointerTarget.VolatilePointer + PointerTarget.Function(6)
        + PointerTarget.ReadOnlyFunction(3) + (PointerTarget.ReadOnlyPointer == null ? 1 : 0);
    reference = null;
    PointerTarget.VolatilePointer = null;
    return result;
}
public static long ReadVolatile() => VolatileReadTarget.Value;
public static long WriteVolatile() {
    VolatileWriteTarget.Value = BodyTrace.Contains("|VolatileWriteTarget|") ? 9 : -9;
    return VolatileWriteTarget.Value;
}
public static long ChangeVolatile() {
    VolatileWriteTarget.Value += 2;
    return VolatileWriteTarget.Value++;
}
private static void AddInteger(ref int value) => value++;
public static void ReferenceVolatile() => AddInteger(ref VolatileWriteTarget.Value);
public static object HasVolatileInstructions() {
    // Instruction checks prove memory ordering without a racy timing test.
    var token = typeof(VolatileWriteTarget).GetField("Value").MetadataToken;
    var reads = false;
    var writes = false;
    foreach (var nested in typeof(Reader).GetNestedTypes(System.Reflection.BindingFlags.NonPublic))
        foreach (var method in nested.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)) {
            var code = method.GetMethodBody()?.GetILAsByteArray();
            if (code == null) continue;
            for (var index = 0; index + 6 < code.Length; index++)
                if (code[index] == 0xfe && code[index + 1] == 0x13 && BitConverter.ToInt32(code, index + 3) == token) {
                    reads |= code[index + 2] == 0x7e;
                    writes |= code[index + 2] == 0x80;
                }
        }
    return reads && writes;
}
public static object DeferredRead() => DeferredTarget.Reader();
public static object NestedRead() => NestedTarget.Helper.Get();
#EndCSharp

#Module ReadTarget
#Import Reader
Reader.BodyTrace .= "|ReadTarget|"
Value := 21

#Module WriteTarget
Value := 5

#Module RefTarget
Value := 5

#Module FuncTarget
#Import Reader
Reader.BodyTrace .= "|FuncTarget|"
Value := 13
Read() => Value

#Module NameTarget
Value := 1
throw Error("nameof started a module")

#Module Holder
#Import Reader
Reader.BodyTrace .= "|Holder|"
#Import HeldTarget as Held
Ready := true

#Module HeldTarget
#Import Reader
Reader.BodyTrace .= "|HeldTarget|"
Ready := true

#Module TypedHolder
#Import __Main as Main
Main.TypedBody := true
#CSharp
public static Keysharp.Runtime.Module Identity = (Keysharp.Runtime.Module)Keysharp.Builtins.Misc.ModuleObject(typeof(TypedTarget));
#EndCSharp

#Module TypedTarget
#Import Reader
Reader.BodyTrace .= "|TypedTarget|"
Ready := true

#Module AutoReadTarget
SetAuto()
#CSharp
public static object Auto { get; set; } = 1L;
public static void SetAuto() => Auto = 17L;
#EndCSharp

#Module AutoWriteTarget
SetAuto()
#CSharp
public static object Auto { get; set; } = 1L;
public static void SetAuto() => Auto = 5L;
#EndCSharp

#Module AutoReadOnly
#Import __Main as Main
Main.ReadOnlyBody := true
#CSharp
public static object Only { get; }
static AutoReadOnly() { Only = "ready"; }
#EndCSharp

#Module IteratorTarget
#Import Reader
Reader.BodyTrace .= "|IteratorTarget|"
Ran := true
#CSharp
public static IEnumerable<long> Values() { yield return 1; }
public static IEnumerable<string> MemberName() { yield return Name(); }
private static string Name([CallerMemberName] string name = "") => name;
#EndCSharp

#Module NativeValue
#Import Reader
Reader.BodyTrace .= "|NativeValue|"
Ran := true
#CSharp
#if WINDOWS
[DllImport("kernel32.dll")]
public static extern uint GetCurrentProcessId();
#else
[DllImport("libc")]
public static extern uint getpid();
#endif
#EndCSharp

#Module NativeVoid
#Import Reader
Reader.BodyTrace .= "|NativeVoid|"
Ran := true
#CSharp
#if WINDOWS
[DllImport("ucrtbase", EntryPoint = "free")]
#else
[DllImport("libc", EntryPoint = "free")]
#endif
public static extern void Release(System.IntPtr pointer);
#EndCSharp

#Module NativeConditional
#Import Reader
Reader.BodyTrace .= "|NativeConditional|"
Ran := true
#CSharp
using Native = System.Runtime.InteropServices.DllImportAttribute;
using OnlyWhenDefined = System.Diagnostics.ConditionalAttribute;
[OnlyWhenDefined("KEYSHARP_NATIVE_CALL_DISABLED")]
#if WINDOWS
[Native("kernel32.dll", EntryPoint = "RtlZeroMemory")]
#else
[Native("libc", EntryPoint = "bzero")]
#endif
public static extern void Clear(System.IntPtr destination, System.UIntPtr length);
#EndCSharp

#Module ReadOnlyStruct
Ran := true
#CSharp
public static readonly System.Drawing.Point Point;
public static readonly int First, Second, Count;
static ReadOnlyStruct() {
    Point.X = 2;
    (First, Second) = (3, 4);
    Count++;
}
#EndCSharp

#Module PointerTarget
#Import Reader
Reader.BodyTrace .= "|PointerTarget|"
Ran := true
#CSharp
public static unsafe int* Pointer;
public static unsafe volatile int* VolatilePointer;
public static unsafe readonly int* ReadOnlyPointer;
public static unsafe delegate*<int, int> Function = &Double;
public static unsafe readonly delegate*<int, int> ReadOnlyFunction = &Double;
private static int Double(int value) => value * 2;
#EndCSharp

#Module VolatileReadTarget
SetValue()
#CSharp
public static volatile int Value = 1;
public static void SetValue() => Value = 21;
#EndCSharp

#Module VolatileWriteTarget
#Import Reader
Reader.BodyTrace .= "|VolatileWriteTarget|"
SetValue()
#CSharp
public static volatile int Value = 1;
public static void SetValue() => Value = 5;
#EndCSharp

#Module DeferredTarget
SetValue()
#CSharp
public static object Value = 1L;
public static Func<object> Reader = () => Value;
public static void SetValue() => Value = 21L;
#EndCSharp

#Module NestedTarget
Value := 21
#CSharp
public static class Helper {
    public static object Get() => value;
}
#EndCSharp

#Module ExpressionValueTarget
#Import Reader
Reader.BodyTrace .= "|ExpressionValueTarget|"
Value := 21

#Module ExpressionReadOnlyTarget
#Import Reader
Reader.BodyTrace .= "|ExpressionReadOnlyTarget|"
SetValue()
#CSharp
public static readonly List<object> Value = new();
public static void SetValue() => Value.Add(34L);
#EndCSharp

#Module ExpressionStorageTarget
#Import Reader
Reader.BodyTrace .= "|ExpressionStorageTarget|"
Initialize()
#CSharp
public static int Value, Out;
public static System.Drawing.Point Point;
public static void Initialize() { Reader.ExpressionTrace += "body,"; Value = 5; Point.X = 2; }
#EndCSharp

#Module ExpressionInterpretedTarget
Value := 21

#Module ExpressionNaturalTarget
Value := 21
#CSharp
public static System.Drawing.Point Point;
#EndCSharp

#Module ExpressionFieldTarget
Ran := true
#CSharp
public static System.Linq.Expressions.Expression<System.Func<int>> Tree;
#EndCSharp
