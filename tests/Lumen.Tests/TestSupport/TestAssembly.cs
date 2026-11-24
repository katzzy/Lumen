using Xunit;

// The suite touches process-wide state (SettingsService.LoadWarning), named pipes,
// and a WPF Application, and several scenarios are deliberately long-running.
// Running collections in parallel buys little and makes those tests racy.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
