# Compile cache and compiled-module dependency checks

NEsper compiles EPL into .NET assemblies. A compiled module (`EPCompiled`) can be saved with
`EPCompiledIOUtil.Write` and deployed later, or, with the compile cache on, reused by a later compile
of the same input. Both rely on a record of what the module was compiled against.

These features are NEsper additions. Java Esper has no dependency record, no deploy-time dependency
check and no compile cache.

## The dependency record

Every compiled module carries a dependency record in its manifest, `EPCompiledManifest.Dependencies`
(of type `EPCompiledDependencies`). It names:

- `Assemblies`: each assembly the module's generated code binds to or was shaped by at compile time
  (event classes, imported classes, single-row and aggregation function classes, classes whose
  constants the EPL read, and the assemblies of their base types and interfaces), and NEsper's own
  assemblies. Each `EPCompiledAssemblyDependency` gives the `Name`, `Version`, `Mvid`, a
  `ContentIdentity` and its `Kind` (`Application` or `NEsper`). The module's own generated assemblies
  are not in it.
- `PathModules`: each path module the module was compiled against, as an `EPCompiledPathDependency`
  with its `ModuleName`, the `Identity` of its compiled output and its generated `AssemblyNames`.
- `PathObjects`: each object the module uses that it does not create itself, as an
  `EPCompiledPathObjectDependency`. Its `Kind` (an `EPCompiledPathObjectKind`) is a named window, table,
  event type, variable, context, declared expression, script, index or inlined class of a path module,
  or a pre-configured event type or variable. It gives the object's `Name` and `ModuleName`, a script's
  `ParameterCount`, an index's named window or table (`InfraKind`, `InfraName`, `InfraModuleName`), and
  `SupplierIdentities`: the `Identity` of each path module that may supply the object. That list is
  empty for a pre-configured object and for an index compiled into a compiler path.

The content identity of an assembly is a SHA-256 over its metadata tables, method bodies, field
initial data, user strings and embedded resources. It leaves out what a rebuild of unchanged source
varies (the module MVID, the PE timestamp and checksum, the debug directory, and the `+<commit>`
suffix of the informational version), so a rebuild of unchanged source keeps its identity, and any
change to the code changes it.

`EPCompiledIOUtil.Write` writes file format version 2, which holds the record. Files in format
version 1, written by earlier releases, still read and deploy; they carry no record and are not
checked. A fire-and-forget query (`CompileQuery`) carries no record.

The record has an encoding version of its own, apart from the file format version. It is now 2; a
record in encoding version 1, written before `PathObjects` was added, still reads and has no path
objects.

An assembly with no file (loaded from bytes, or in a single-file application) is recorded by its MVID
only, so a saved module matches only the same build of such an assembly.

## The deploy check

Deploying a module with a record checks every recorded dependency before any of the module's
generated code runs. Each assembly is bound the way the deployment's generated code would bind it
(through the deployment's load context, including a split-load copy and the application's
`AssemblyLoadContext.Resolving` hooks), and each path module must be deployed as it was compiled.

The check goes in this order, and the first mismatch refuses the deploy:

1. **Assemblies.** When an assembly is missing or now binds to other code, the deploy fails with an
   `EPDeployException` that names the assembly and its version and says that it differs from what the
   module was compiled against.
2. **Path objects.** When no object of the recorded name and module name is deployed, the deploy fails
   with an `EPDeployPreconditionException`, for example "Required dependency named window 'MyWindow'
   module 'MyModule' cannot be found". Deploying the path module that has the object fixes it.
3. **Path modules.** When the objects are deployed, but from another compile of their module, the
   deploy fails with an `EPDeployException` that says the module was "compiled against a different
   compile of a module on its path" and names the path module (an unnamed module by a generated
   assembly name).

Recompiling the module against what is deployed fixes the first and the last. Nothing of the refused
deployment is left behind.

In a rollout, an item can use the objects that the items before it bring into the path. When an object
that the record cannot tie to any path module (such as an index compiled into a compiler path) is not
deployed, the check cannot tell whether an earlier item brings it. It is then judged after the item's
code is loaded, once the earlier items' objects are in the path, and a missing one is refused with the
same `EPDeployPreconditionException`.

Examples of what is refused: an event property removed or its type changed, a method body changed
under the same name and version, a changed `const` the EPL used, a lower assembly version, a path
module undeployed or recompiled, or another NEsper build.

## The compile cache

The compile cache is off by default. It is turned on through the compiler configuration, with a
directory you choose; there is no default directory:

```csharp
var configuration = new Configuration();
configuration.Compiler.Cache.Enabled = true;
configuration.Compiler.Cache.Directory = @"C:\MyApp\epl-cache";

var compiled = EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(configuration));
```

The same settings can be made in the XML configuration file, with a `cache` element in the
`compiler` section:

```xml
<esper-configuration xmlns="http://www.espertech.com/schema/esper">
  <compiler>
    <cache enabled="true" directory="C:\MyApp\epl-cache"/>
  </compiler>
</esper-configuration>
```

Both attributes are optional. The directory is taken as written, as in code. A configuration read
from XML behaves exactly like the same settings made in code, including the error when the cache is
turned on without a directory. Without the `cache` element the cache is off.

`ConfigurationCompilerCache` has two members:

| Member | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Serve compiles from the cache directory and store them there. |
| `Directory` | `null` | The cache directory. Turning the cache on without a directory makes every compile fail with an `EPCompileException` that says so. |

With the cache on, the compile call does not change. A compile of the same input (the same EPL text
or `Module`, the same configuration and the same path modules) is served the stored result of an
earlier compile, from the same process or a later one, when every assembly in that result's
dependency record still binds to the same code. Otherwise the module is compiled afresh and the
result is stored. The same EPL compiled against two builds of one library (same name and version,
different code) gets two entries, and each build is served its own.

A served result is an ordinary `EPCompiled`: it carries its dependency record, and deploying it runs
the same deploy check as any other module.

### What is not served

A compile is compiled afresh and not stored when its output can depend on something the cache
cannot see:

- any `CompilerOptions` member is set other than `PathCache` (the options are callbacks);
- the configuration has transient values (`Common.TransientConfiguration`);
- a `Module` has a `UserObjectCompileTime`;
- the configuration holds a value of a type the cache cannot compare, for example a variable's
  `InitializationValue` that is not a string, number, boolean or enum, or an Avro schema object;
- an XML event type names its schema by `SchemaResource` (`SchemaText` is fine), whether in the
  configuration or in the EPL through `@XMLSchema(SchemaResource=...)` on `create xml schema`; any EPL
  text that mentions `SchemaResource`, even in a comment, compiles without the cache;
- the container supplies its own type resolver, serializer factory or metadata reference provider;
- a runtime path is given whose runtime has configured event types or variables of its own.

Fire-and-forget queries (`CompileQuery`) are never served from or stored in the cache: they always
compile.

A compile with database references configured (`Common.DatabaseReferences`) is not stored, so it
is not served from the cache: the database metadata it may read is not part of the cache key.

Changing anything in the input (EPL, configuration, a path module) compiles afresh. When in doubt
the cache misses: any change to an assembly that holds event or function classes misses every entry
that uses it, and any other build of NEsper misses every entry.

### The cache directory

Entries are stored as `<directory>/<key>/<record hash>.epc`. Each is a compiled module file (it can
be read with `EPCompiledIOUtil.Read`) followed by a checksum. At most 8 entries are kept per input;
the least recently used is removed first. The cap is per input, so the directory grows with the
number of distinct inputs compiled with it and has no overall limit.

The directory also holds `identities`, a memo of the content identity of every assembly a served
compile checks (NEsper's own and the application's), keyed by file path, length, last-write time and
MVID, so a new process does not identify an unchanged assembly again and a changed file is
identified afresh.

Deleting the directory, or any of its contents, is always safe: a missing entry is simply compiled
afresh (a compile writing to the directory at that moment logs a warning and goes on). After a NEsper
upgrade every existing entry misses, so clearing the directory then reclaims all of its space.

Compiles in one process or in several processes can share one directory: entries are written to a
temporary file and renamed into place, so no compile reads a partly written entry. A damaged or
truncated entry is treated as a miss: it is logged as a warning that names its file, removed, and
the module is compiled afresh. Any other failure to read or write the directory is logged and the
compile goes on without the cache.

### Speed-up

A compile served from the cache typically costs about as much as reading and deploying a saved
module file: within about 10% of it, measured on a test machine for modules of 2 and 60
statements, where serving the compile itself took about 15 ms. A fresh compile in a new process
costs about 1 to 2.4 seconds for the same modules. Actual figures depend on the module and the
machine.
