using System.Runtime.Versioning;

[assembly: SupportedOSPlatform("windows10.0.19041")]

// Native tests create processes, AppContainer profiles and pipes; run them one class at a time so a concurrent
// unconfined control (Process.Start) can never inherit a confined launch's pipe ends. Concurrency is tested explicitly.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
[assembly: AssemblyFixture(typeof(Forum.Worker.Tests.NativeEnvironment))]
