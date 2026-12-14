// 反射式测试宿主：在沙箱里 vstest 的 testhost 无法 OpenProcess 父进程时，
// 用它直接跑测试程序集里的全部 [Fact]（按顺序、无并行）。
// 用法：dotnet run --project tests/AgentDock.Tests.Runner -c Debug
// 退出码 = 失败数。
using System.Reflection;
using Xunit;

// 沙箱里 testhost 与宿主进程都写不了真实 %TEMP%——把 TEMP/TMP 重定向到工作区，
// 让被测代码里所有 Path.GetTempPath() 自动落到可写位置。
var workspaceRoot = AppContext.BaseDirectory;
while (workspaceRoot is not null && !File.Exists(Path.Combine(workspaceRoot, "AgentDock.slnx")))
{
    workspaceRoot = Path.GetFullPath(Path.Combine(workspaceRoot, ".."));
}
if (workspaceRoot is not null)
{
    var tempRoot = Path.Combine(workspaceRoot, "artifacts", "test-temp");
    Directory.CreateDirectory(tempRoot);
    Environment.SetEnvironmentVariable("TEMP", tempRoot);
    Environment.SetEnvironmentVariable("TMP", tempRoot);
}

var baseDir = AppContext.BaseDirectory;
var testAssemblyPath = Path.Combine(baseDir, "AgentDock.Tests.dll");
if (!File.Exists(testAssemblyPath))
{
    Console.Error.WriteLine("找不到测试程序集：" + testAssemblyPath);
    return 1;
}

var assembly = Assembly.LoadFrom(testAssemblyPath);
var testTypes = assembly.GetTypes()
    .Where(t => t.IsClass && !t.IsAbstract && t.IsPublic)
    .OrderBy(t => t.FullName)
    .Select(t => (Type: t, Methods: t
        .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
        .Where(m => m.GetCustomAttribute<FactAttribute>() is not null)
        .ToArray()))
    .Where(x => x.Methods.Length > 0)
    .ToArray();

var passed = 0;
var failures = new List<(string Name, Exception Error)>();
var stopwatch = System.Diagnostics.Stopwatch.StartNew();

foreach (var (type, methods) in testTypes)
{
    object? instance = null;
    var needsInstance = methods.Any(m => !m.IsStatic);
    if (needsInstance)
    {
        var ctor = type.GetConstructor(Type.EmptyTypes);
        if (ctor is null)
        {
            failures.Add((type.FullName + " (ctor)", new InvalidOperationException("缺少无参构造函数，反射宿主无法实例化。")));
            continue;
        }
        instance = ctor.Invoke(Array.Empty<object?>());
    }

    foreach (var method in methods)
    {
        var name = $"{type.FullName}.{method.Name}";
        try
        {
            var result = method.Invoke(instance, Array.Empty<object?>());
            if (result is Task task)
            {
                task.GetAwaiter().GetResult();
            }
            else if (result is ValueTask valueTask)
            {
                valueTask.AsTask().GetAwaiter().GetResult();
            }
            else if (result is IAsyncEnumerable<object?>)
            {
                throw new InvalidOperationException("反射宿主不支持 IAsyncEnumerable 测试。");
            }
            passed++;
            Console.WriteLine($"PASS  {name}");
        }
        catch (Exception error)
        {
            var actual = error is TargetInvocationException tie ? tie.InnerException ?? tie : error;
            failures.Add((name, actual));
            Console.WriteLine($"FAIL  {name}  {actual.GetType().Name}: {actual.Message}");
            Console.WriteLine(actual.StackTrace);
        }
    }
}

stopwatch.Stop();
Console.WriteLine();
Console.WriteLine($"总计 {passed + failures.Count}：通过 {passed}，失败 {failures.Count}，耗时 {stopwatch.Elapsed.TotalSeconds:0.0}s。");
return failures.Count;
