// RenderBudget is process-wide static state (DeferredTeardownTests flips it); classes must not interleave.
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]
