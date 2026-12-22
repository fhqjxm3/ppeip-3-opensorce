using System;
using System.IO;
using System.Reflection;

namespace ppiep.Core;

public static class DependencyResolver
{
    private static bool _registered;
    private static string _dir = "";

        public static string? ResolvePath(string assemblyFullName, string directory)
    {
        if (string.IsNullOrWhiteSpace(assemblyFullName) || string.IsNullOrWhiteSpace(directory))
            return null;
        string? simple;
        try { simple = new AssemblyName(assemblyFullName).Name; }
        catch { return null; }
        if (string.IsNullOrEmpty(simple)) return null;
        if (simple.IndexOfAny(new[] { '/', '\\', ':' }) >= 0) return null;
        string path = Path.Combine(directory, simple + ".dll");
        return File.Exists(path) ? path : null;
    }

        public static void Register(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("directory required", nameof(directory));
        if (_registered) return;
        _dir = directory;
        _registered = true;
        AppDomain.CurrentDomain.AssemblyResolve += OnResolve;
    }

    private static Assembly? OnResolve(object? sender, ResolveEventArgs e)
    {
        string? path = ResolvePath(e.Name, _dir);
        if (path == null) return null;
        string? requester = e.RequestingAssembly?.GetName().Name;
        if (requester != null
            && !requester.StartsWith("ppiep", StringComparison.Ordinal)
            && !File.Exists(Path.Combine(_dir, requester + ".dll")))
            return null;
        try { return Assembly.LoadFrom(path); }
        catch { return null; }
    }
}
