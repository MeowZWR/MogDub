using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;

namespace MogDub.Tests;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class TestFactAttribute : Attribute;

internal static class Assert
{
    public static void True(bool condition, string? message = null)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message ?? "Expected condition to be true.");
        }
    }

    public static void False(bool condition, string? message = null)
    {
        if (condition)
        {
            throw new InvalidOperationException(message ?? "Expected condition to be false.");
        }
    }

    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException(
                message ?? $"Expected <{expected}>, but got <{actual}>.");
        }
    }

    public static void NotNull(object? value, string? message = null)
    {
        if (value is null)
        {
            throw new InvalidOperationException(message ?? "Expected non-null value.");
        }
    }

    public static void Null(object? value, string? message = null)
    {
        if (value is not null)
        {
            throw new InvalidOperationException(message ?? $"Expected null value, got <{value}>.");
        }
    }

    public static void Contains(string expectedSubstring, string actual, string? message = null)
    {
        if (actual is null || !actual.Contains(expectedSubstring, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                message ?? $"Expected string to contain <{expectedSubstring}>, actual: <{actual}>.");
        }
    }
}

internal static class Program
{
    public static int Main(string[] args)
    {
        var filter = args.Length > 0 ? args[0] : null;
        var assembly = Assembly.GetExecutingAssembly();
        var methods = assembly.GetTypes()
            .SelectMany(static t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
            .Where(static m => m.GetCustomAttribute<TestFactAttribute>() != null)
            .OrderBy(static m => m.DeclaringType?.Name, StringComparer.Ordinal)
            .ThenBy(static m => m.Name, StringComparer.Ordinal)
            .ToList();

        var passed = 0;
        var failed = 0;
        var swTotal = Stopwatch.StartNew();

        foreach (var method in methods)
        {
            var fullName = $"{method.DeclaringType?.Name}.{method.Name}";
            if (!string.IsNullOrWhiteSpace(filter) &&
                !fullName.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var sw = Stopwatch.StartNew();
            try
            {
                object? instance = method.IsStatic ? null : Activator.CreateInstance(method.DeclaringType!);
                method.Invoke(instance, null);
                sw.Stop();
                passed++;
                Console.WriteLine($"[PASS] {fullName} ({sw.ElapsedMilliseconds} ms)");
            }
            catch (TargetInvocationException ex)
            {
                sw.Stop();
                failed++;
                var inner = ex.InnerException ?? ex;
                Console.Error.WriteLine($"[FAIL] {fullName} ({sw.ElapsedMilliseconds} ms): {inner.Message}");
                Console.Error.WriteLine(inner.StackTrace);
            }
            catch (Exception ex)
            {
                sw.Stop();
                failed++;
                Console.Error.WriteLine($"[FAIL] {fullName} ({sw.ElapsedMilliseconds} ms): {ex.Message}");
                Console.Error.WriteLine(ex.StackTrace);
            }
        }

        swTotal.Stop();
        Console.WriteLine($"Total: {passed + failed}, Passed: {passed}, Failed: {failed} ({swTotal.ElapsedMilliseconds} ms)");
        return failed == 0 ? 0 : 1;
    }
}
