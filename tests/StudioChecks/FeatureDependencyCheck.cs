using ValenceWorks.Rivetline;
using ValenceWorks.Rivetline.Studio;

internal static class FeatureDependencyCheck
{
    internal static void Run()
    {
        PackageArchive[] pins = [new("Orders", "1.0.0", ""), new("Shared", "2.0.1", "")];
        var graph = new FeatureDependencies("API", [
            new("Order", "Orders", ["Archive", "BuiltIn"], [new("Archive", "Shared", "[2.0,3.0)", false)]),
            new("Archive", "Shared", ["Store"]), new("Store", "Shared", []), new("BuiltIn", null, []),
            new("Old", "Orders", [], [new("Archive", null, null, true)]),
            new("Loop", "Orders", ["Next"]), new("Next", "Orders", ["Loop"]),
            new("Leaf", "Orders", ["Missing"]), new("Root", "Orders", ["Leaf"])]);
        var findings = graph.Audit(pins);
        if (!findings.Select(x => x.Kind).Order().SequenceEqual(["conflict", "cycle", "missing"]))
            throw new Exception("Incomplete catalog findings.");
        if (!graph.Owners(["Order", "Store"]).SequenceEqual(["Orders", "Shared"]))
            throw new Exception("Shared providers must appear once. Built-ins have no archive.");
        if (!graph.RequiredFeatures(["Order"]).SetEquals(["Order", "Archive", "Store", "BuiltIn"]))
            throw new Exception("Designer assets must follow all required features, including transitive ones.");
        var resolved = FeatureDependencies.ResolveNames([
            new("Order", "Orders.Place", "Orders", ["Shared.Archive"], [], null, null, [], []),
            new("Store", "Shared.Archive", "Shared", [], [], null, null, [], [])]);
        if (!resolved[0].Requires.SequenceEqual(["Store"]))
            throw new Exception("Host discovery must map references across packages by exact manifest ID.");
        graph.Validate(["Order"], pins);
        Reject(() => graph.Validate(["Order", "Old"], pins), "Conflicts with Archive");
        Reject(() => graph.Validate(["Order"], [pins[0], pins[1] with { Version = "3.0.0" }]), "[2.0,3.0)");
        Reject(() => graph.Owners(["Root"]), "Root → Leaf → Missing");
        Reject(() => graph.Owners(["Loop"]), "Loop → Next → Loop");
        Reject(() => new FeatureDependencies("API", [new("Same", "Left", []), new("Same", "Right", [])]), "Left and Right");
        Console.WriteLine("Passed feature closure, built-ins, missing providers, cycles, conflicts, ambiguity and package ranges.");
    }

    private static void Reject(Action action, string reason)
    {
        try { action(); }
        catch (ArgumentException ex) when (ex.Message.Contains(reason, StringComparison.Ordinal)) { return; }
        throw new Exception("Expected a dependency error mentioning " + reason);
    }
}
