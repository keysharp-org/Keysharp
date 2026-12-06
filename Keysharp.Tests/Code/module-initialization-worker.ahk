#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#SingleInstance Off
#Include <assert>
#Import Worker

WorkerRuns := 0
Requested := Worker
AssertEq(Worker.Result, true, A_LineNumber)
AssertEq(WorkerRuns, 1, A_LineNumber)
FileAppend("pass", "*")

#Module Worker
#Import __Main as Main
Main.WorkerRuns += 1
Result := TryWorker()
#CSharp
public static object TryWorker() {
    var task = System.Threading.Tasks.Task.Run(static () => Ping());
    return task.Wait(1000);
}
public static long Ping() => 42;
#EndCSharp
