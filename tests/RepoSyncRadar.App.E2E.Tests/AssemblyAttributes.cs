using Xunit.Sdk;
using Xunit.v3;

// E2E tests share one WPF app child process. Keep assembly-wide parallelization
// disabled so any future E2E collection cannot race that process for WebView2
// state or CDP ports.
[assembly: Parallelization(Mode = ParallelMode.None)]
