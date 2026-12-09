using System.Diagnostics;

namespace Haa.Wpf.Tests;

public sealed class AssertException(string message) : Exception(message);

public static class Assert
{
    public static void True(bool condition, string? message = null)
    {
        if (!condition) throw new AssertException(message ?? "Expected true, got false.");
    }

    public static void False(bool condition, string? message = null)
    {
        if (condition) throw new AssertException(message ?? "Expected false, got true.");
    }

    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertException(message ?? $"Expected '{expected}', actual '{actual}'.");
    }

    public static void NotNull(object? value, string? message = null)
    {
        if (value is null) throw new AssertException(message ?? "Expected non-null.");
    }

    public static void Contains(string expectedSubstring, string? actual, string? message = null)
    {
        if (actual is null || !actual.Contains(expectedSubstring, StringComparison.Ordinal))
            throw new AssertException(message ?? $"Expected '{actual}' to contain '{expectedSubstring}'.");
    }
}

public sealed class TestRunner
{
    private readonly List<(string Name, Func<Task> Body)> _tests = [];

    public void Add(string name, Action body) => _tests.Add((name, () => { body(); return Task.CompletedTask; }));
    public void AddAsync(string name, Func<Task> body) => _tests.Add((name, body));

    public async Task<int> RunAsync()
    {
        var sw = Stopwatch.StartNew();
        int passed = 0, failed = 0;

        foreach (var (name, body) in _tests)
        {
            try
            {
                await body();
                passed++;
                Console.WriteLine($"  [PASS] {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.Error.WriteLine($"  [FAIL] {name}: {ex.Message}");
            }
        }

        sw.Stop();
        Console.WriteLine($"Haa.Wpf.Tests: {passed}/{passed + failed} passed ({sw.ElapsedMilliseconds} ms)");
        return failed == 0 ? 0 : 1;
    }
}
