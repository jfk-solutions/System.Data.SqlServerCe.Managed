# System.Data.SqlServerCe.Managed

A fully managed implementation of SQL Server Compact for .NET, targeting Windows, Linux and macOS. The goal is to replace the reference to System.Data.SqlServerCe while keeping existing namespaces, application code and SDF files.

**Experimental.** Compatibility is in development. Use disposable copies of databases. See the [implementation plan](docs/roadmap.md) for release criteria.

## Reference material

We study the [Go reader](https://github.com/jamestjat/sqlce/tree/c4362d519f8002d9b627f956f6b2fb60efedcbcc) and [C++ reader](https://github.com/boykopovar/sqlce/tree/b5bade934794a0763ffaa370512c03ab9ce5b60e) for file format information. The implementation is written in C#. Microsoft's SQL Server Compact 4.0 provider is the compatibility reference for Windows integration tests.
