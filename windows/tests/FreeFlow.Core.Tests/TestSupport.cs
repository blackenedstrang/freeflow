using System.Runtime.CompilerServices;

namespace FreeFlow.Core.Tests;

internal sealed class TestFailure(string message) : Exception(message);

internal static class T
{
    public static void Expect(bool condition, string message, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        if (!condition) throw new TestFailure($"{Path.GetFileName(file)}:{line}: {message}");
    }

    public static void Equal<TValue>(TValue actual, TValue expected, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        if (!EqualityComparer<TValue>.Default.Equals(actual, expected))
        {
            throw new TestFailure($"{Path.GetFileName(file)}:{line}: expected <{expected}> but got <{actual}>");
        }
    }

    public static void SequenceEqual<TValue>(IEnumerable<TValue> actual, IEnumerable<TValue> expected, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        var a = actual.ToList();
        var e = expected.ToList();
        if (!a.SequenceEqual(e))
        {
            throw new TestFailure($"{Path.GetFileName(file)}:{line}: expected [{string.Join(", ", e)}] but got [{string.Join(", ", a)}]");
        }
    }

    public static void Approximately(double actual, double expected, double tolerance = 0.0001, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        if (Math.Abs(actual - expected) > tolerance) throw new TestFailure($"{Path.GetFileName(file)}:{line}: expected ≈{expected} but got {actual}");
    }

    public static TException Throws<TException>(Action action, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException ex)
        {
            return ex;
        }

        throw new TestFailure($"{Path.GetFileName(file)}:{line}: expected {typeof(TException).Name}");
    }

    public static string TempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "freeflow-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
