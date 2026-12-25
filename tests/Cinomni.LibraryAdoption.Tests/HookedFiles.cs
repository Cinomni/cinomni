using System.Reflection;
using System.Runtime.ExceptionServices;
using Cinomni.Import.Application;
using Cinomni.Import.Files;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>The real files, with something that happens just before one of the operations on them.</summary>
public class HookedFiles : DispatchProxy
{
    private readonly LocalImportFileSystem _inner = new();
    private LibraryLab _lab = null!;

    internal static IImportFileSystem With(LibraryLab lab)
    {
        var proxy = Create<IImportFileSystem, HookedFiles>();
        ((HookedFiles)(object)proxy)._lab = lab;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        try
        {
            _lab.BeforeFile?.Invoke(method!.Name, args!);
            return method!.Invoke(_inner, args);
        }
        catch (TargetInvocationException e)
        {
            ExceptionDispatchInfo.Throw(e.InnerException!);
            throw;
        }
    }
}
