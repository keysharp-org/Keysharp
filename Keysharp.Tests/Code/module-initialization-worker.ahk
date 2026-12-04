#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#SingleInstance Off
#Include <assert>
#Import Worker

AssertEq(Module.HasStarted(Worker), false, A_LineNumber)
Module.Start(Worker)
AssertEq(Worker.Result, true, A_LineNumber)
AssertEq(Module.HasStarted(Worker), true, A_LineNumber)
FileAppend("pass", "*")

#Module Worker
Result := TryWorker()
#CSharp
public static object TryWorker() {
    var task = System.Threading.Tasks.Task.Run(static () => Ping());
    return task.Wait(1000);
}
public static long Ping() => 42;
#EndCSharp
