# Migrating a SQL CE 4 client

This guide covers the SqlServerCe.Managed 1.0.0 package. It targets applications running on .NET 8 or later. Compare the [tested combinations](compatibility.md) with the runtime, schema and access patterns of the application before changing a reference.

## Source compatibility changes after preview 5

The current source uses CE 4 parameter names for named arguments. For example, use `new SqlCeCommand(commandText: sql, connection: db)` and `command.Parameters.AddWithValue(parameterName: "@id", value: 1)`. Both SetValues methods accept a single object array. Pass `record.SetValues(new object[] { 1, "Alice" })` when migrating code that used separate arguments in earlier managed builds.

Set Precision and Scale on a variable typed as SqlCeParameter. As in CE 4, those properties are hidden on the concrete class. Access through DbParameter or IDbDataParameter reads zero and ignores writes.

## Write timing in 1.0

The default Flush Interval of 10 seconds now applies when omitted. The timer now uses the configured seconds directly. Short intervals can increase the frequency of full-file replacements. A file copy made while a connection is open may contain an earlier commit. Close all sessions before copying and handle exceptions from close. For a write that must reach the file before returning, use a transaction and call `Commit(CommitMode.Immediate)`. Committing an empty transaction does not flush earlier work.

To retain preview 4 synchronous publication for existing code, set this process-wide switch before the first connection opens.

```csharp
AppContext.SetSwitch("System.Data.SqlServerCe.Managed.SynchronousWrites", true);
```

The optional BatchResultSetInserts mode still publishes its private batch synchronously when the cursor flushes.

## Build a local package

From the repository root, run the following command with a .NET 8 or newer SDK.

```sh
dotnet pack src/System.Data.SqlServerCe.csproj -c Release
```

The local feed directory is `src/bin/Release`. The output is `SqlServerCe.Managed.1.0.0.nupkg`. No public feed is required. NuGet caches packages by ID and version. When rebuilding changed sources, use a fresh packages directory or pass a unique version such as `-p:PackageVersion=1.0.1-local.1` and update the consumer's version accordingly.

To verify the exact package before installing it, run the isolated client from PowerShell 7 with .NET 8 and 10 available.

```powershell
./tests/VerifyPackage.ps1 -PackagePath ./src/bin/Release/SqlServerCe.Managed.1.0.0.nupkg
```

## Replace the dependency

1. Close all database connections. Preserve the original application binaries and make a backup of each SDF file. Test on copies in a separate directory.
2. Remove the reference to Microsoft.SqlServer.Compact or the direct reference to the original System.Data.SqlServerCe.dll from the test application. Check transitive dependencies and output-copy steps for a second copy of that assembly.
3. Use NuGet.org or add the local feed to the application's package sources. Add the following reference to the application project.

```xml
<ItemGroup>
  <PackageReference Include="SqlServerCe.Managed" Version="[1.0.0]" />
</ItemGroup>
```

4. Restore and rebuild into a clean output directory. Keep `using System.Data.SqlServerCe;` and existing provider types. There is no native SQL CE installation step. For factory-based applications that resolve providers by name, register the invariant name used by the application at startup.

```csharp
System.Data.Common.DbProviderFactories.RegisterFactory(
    "System.Data.SqlServerCe.4.0", System.Data.SqlServerCe.SqlCeProviderFactory.Instance);
```

5. Open an existing CE 4 copy with its connection string. Only call `SqlCeEngine.CreateDatabase()` for a new file. Check [supported options and SQL features](../README.md) before changing connection strings. Avoid logging credentials. Use the engine's Upgrade operation on a separate working copy for supported CE 3.5 SP2 files.
6. Verify schema discovery, representative queries, transaction rollback, committed writes, close and reopen. Check row counts, generated keys, relationships and binary values. On Windows, reopen the output with the original provider in a separate process to verify interchange in both directions.

## Override a transitive dependency

Run `dotnet list package --include-transitive` in the application directory. If another package brings in `Microsoft.SqlServer.Compact`, keep that library and put both references in the **executable project's** `.csproj`. Edit any existing reference in place.

```xml
<ItemGroup>
  <PackageReference Include="Microsoft.SqlServer.Compact" Version="4.0.8876.1"
                    ExcludeAssets="all" PrivateAssets="all" />
  <PackageReference Include="SqlServerCe.Managed" Version="[1.0.0]" />
</ItemGroup>
```

Use the Microsoft version required by the dependency graph. NuGet still restores that package. `ExcludeAssets` keeps its assets out of the app, and `PrivateAssets` prevents the reference from flowing to consumers. Publish to an empty directory and check that the only `System.Data.SqlServerCe.dll` comes from the managed package. Remove any custom build steps that copy the original DLL.

The [sample app](../samples/TransitiveClient/App/App.csproj) calls a [library](../samples/TransitiveClient/Legacy/LegacyStore.cs) compiled for .NET Framework 4.7.2 against Microsoft's signed assembly. NuGet reports NU1701 because it selected .NET Framework assets for a modern .NET host. Test the library's actual calls before deploying. Libraries that expose signed SQL CE types in public signatures or enforce the original public key token may require recompilation. The executable must run on .NET 8 or later.

## Test the packaged assembly

The [sample project](../samples/PackageClient/PackageClient.csproj) has only a PackageReference. With PowerShell 7, a .NET 10 or later SDK, and the .NET 8 and 10 targeting packs and runtimes installed, run the following from the repository root.

```powershell
./tests/VerifyPackage.ps1
```

The test packs the project, inspects the archive and assembly metadata, copies the sample to a temporary directory, restores from the isolated feed and compares the SHA-256 digest of each deployed provider with the packaged DLL. The [client](../samples/PackageClient/Program.cs) creates a disposable encrypted database and verifies a committed update after reopening it. To repeat both runs with another installed architecture, pass `-AdditionalHost` with the full path of its dotnet executable.

Run `./tests/VerifyPackage.ps1 -VerifyTransitive` to also restore the Microsoft package from NuGet.org, pack the legacy library separately, publish the sample app and verify a committed write on both runtimes.

## Existing binaries and rollback

The assembly name is System.Data.SqlServerCe and its assembly version is 4.0.0.0. The DLL is unsigned. On Windows, Linux and macOS, .NET 8 and 10 have both run the same [precompiled test client](../tests/Framework/Client.cs) built against the Microsoft provider. Programs that enforce Microsoft's public key token, use unsupported members or run on the .NET Framework runtime need separate evaluation. The package does not target .NET Framework.

To roll back, close the test application, restore the original dependencies and deploy the original binaries with the untouched database backup. Preserve any changed test files separately for comparison. Replacing the assembly does not reverse database changes.

## Plug-in hosts

When a plug-in has its own `AssemblyLoadContext`, decide which copy of the provider owns connections to a database. The [test host](../tests/Framework/PluginHost.cs) runs the same precompiled CE 4 client with two loading policies.

| Policy | How the host resolves the provider | When to use it |
| --- | --- | --- |
| Shared | Return the host's provider assembly from the plug-in context's `Load` override. | The host and plug-in exchange SQL CE objects or open the same database. |
| Private | Call `LoadFromAssemblyPath` on the plug-in context with the absolute path to the managed DLL. | The plug-in owns its database and keeps all SQL CE objects inside its context. |

Each private copy has separate static state, including the open-file registry. Types from different copies have different identities even when their full names match. Dispose readers, commands, transactions and connections before unloading the plug-in. Release host references to plug-in objects and event handlers.

On Windows, Linux and macOS, the [verification script](../tests/Framework/Verify.ps1) checks both policies on .NET 8 and 10. It verifies which assembly handled the request and checks that the collectible context can be reclaimed after the client exits. Each run uses its own database. These checks do not cover simultaneous writes from independent provider copies or hosts that enforce Microsoft's public key token.

## Data directory

Set `AppDomain.CurrentDomain.SetData("DataDirectory", directory)` before opening a connection or running an engine operation. A leading `|DataDirectory|` in the data source resolves against this directory, falling back to the application base directory. The connection's public `DataSource` retains the token. Use relative paths after the token. The managed provider accepts either slash direction on all hosts. The token does not restrict access to that directory.
