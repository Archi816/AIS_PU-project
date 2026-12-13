using Xunit;

// LemsFactory passes its database paths through process-wide environment variables,
// so two factories (ApiTests, DemandApiTests) must not start at the same time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
