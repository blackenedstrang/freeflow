using System.Reflection;

namespace FreeFlow.Core.Tests;

/// <summary>Runs every static method named Test* in this assembly. No test framework dependency.</summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var filter = args.Length > 0 ? args[0] : null;
        var tests = typeof(Program).Assembly.GetTypes()
            .Where(t => t.IsClass && t.IsAbstract && t.IsSealed) // static classes
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Select(m => (Type: t, Method: m)))
            .Where(x => x.Method.Name.StartsWith("Test", StringComparison.Ordinal) && x.Method.GetParameters().Length == 0)
            .Where(x => filter is null || $"{x.Type.Name}.{x.Method.Name}".Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Type.Name, StringComparer.Ordinal).ThenBy(x => x.Method.Name, StringComparer.Ordinal)
            .ToList();
        var failures = 0;
        foreach (var (type, method) in tests)
        {
            var name = $"{type.Name}.{method.Name}";
            try
            {
                var result = method.Invoke(null, null);
                if (result is Task task) await task.ConfigureAwait(false);
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException { InnerException: { } i } ? i : ex;
                failures++;
                Console.WriteLine($"FAIL {name}: {inner.GetType().Name}: {inner.Message}");
            }
        }

        Console.WriteLine($"{tests.Count - failures}/{tests.Count} tests passed");
        return failures == 0 && tests.Count > 0 ? 0 : 1;
    }
}
