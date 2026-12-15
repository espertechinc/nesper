using BenchmarkDotNet.Running;

using NEsper.Benchmarks.Micro.Compile;

// plain programs with their own exit code, not BenchmarkDotNet benchmarks
switch (args.Length > 0 ? args[0] : null) {
    case "compile-references":
        return CompileReferencesBenchmark.DefaultAgainstReferencesReadAnew();
    case "compile-references-check":
        return CompileReferencesCheck.CompileSucceedsOnceAnUnreadableAssemblyFileIsBack();
}

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
return 0;
