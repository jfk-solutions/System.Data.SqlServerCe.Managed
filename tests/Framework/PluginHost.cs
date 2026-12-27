using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;

// Keep the host independent of the provider. The client requests the signed
// CE 4 assembly and the host explicitly selects the implementation to use.
sealed class PluginHost : AssemblyLoadContext
{
    const string Provider = "System.Data.SqlServerCe";
    readonly string path;
    readonly Assembly? shared;
    bool resolved;

    PluginHost(string path, Assembly? shared) : base(isCollectible: true)
    {
        this.path = path;
        this.shared = shared;
    }

    protected override Assembly? Load(AssemblyName name)
    {
        if (name.Name != Provider) return null;
        if (name.Version != new Version(4, 0, 0, 0) || name.GetPublicKeyToken() is not { Length: 8 })
            throw new InvalidOperationException("Expected a signed CE 4 request.");
        resolved = true;
        return shared ?? LoadFromAssemblyPath(path);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference Run(string root, string fixture, Assembly? shared)
    {
        string mode = (shared == null ? "private" : "shared") + Environment.Version.Major;
        string source = Path.Combine(root, mode + "-legacy.sdf");
        File.Copy(fixture, source);
        var context = new PluginHost(Path.Combine(root, Provider + ".dll"), shared);
        try
        {
            var client = context.LoadFromAssemblyPath(Path.Combine(root, "Client.exe"));
            string[] args = { source, Path.Combine(root, mode + "-new.sdf"), Environment.Version.Major.ToString() };
            if (client.EntryPoint!.Invoke(null, new object[] { args }) is not 0 || !context.resolved)
                throw new Exception("Client did not bind the provider.");
            var reference = client.GetReferencedAssemblies().Single(a => a.Name == Provider);
            var bound = context.LoadFromAssemblyName(reference);
            if (shared != null ? bound != shared : GetLoadContext(bound) != context)
                throw new Exception("Unexpected provider load context.");
            return new WeakReference(context, trackResurrection: true);
        }
        finally { context.Unload(); }
    }

    static void Main(string[] args)
    {
        string root = Path.GetFullPath(args[0]);
        var shared = Default.LoadFromAssemblyPath(Path.Combine(root, Provider + ".dll"));
        foreach (var provider in new Assembly?[] { shared, null })
        {
            var weak = Run(root, args[1], provider);
            for (int attempt = 0; attempt < 30 && weak.IsAlive; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(50);
            }
            string mode = provider == null ? "private" : "shared";
            if (weak.IsAlive) throw new Exception("Plugin stayed alive with " + mode + " provider.");
            Console.WriteLine("Unloaded plugin with " + mode + " provider.");
        }
    }
}
