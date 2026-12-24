using Meep2.SDK.Machines;
using Meep2.Tests.Support;

namespace Meep2.Tests.Machines;

/// <summary>Machine blocks that don't load, and what they say (change-check.md, Q547–Q553).</summary>
public class MachineSyntaxTests
{
    // Loads a machine and a Change that uses it, without running, and gives what loading said.
    private static async Task<string> Problems(string machine, string use = "Change Door name=\"front\"")
    {
        var run = await TestRun.Start(machine + "\n\nSay \"push\"\n    " + use + "\n        Sink\n", run: false, machines: new MemoryMachines());
        return run.Diagnostics;
    }

    [Test]
    public async Task A_good_machine_loads()
    {
        var said = await Problems("""
            machine Door
                shut
                    on "push" -> open
                open
                    on "push" -> shut
            """);
        await Assert.That(said).IsEmpty();
    }

    [Test]
    public async Task A_move_to_a_state_the_machine_lacks_is_an_error_at_its_target()
    {
        var said = await Problems("""
            machine Door
                shut
                    on "push" -> ajar
                open
            """);
        await Assert.That(said).Contains("(3,22)");
        await Assert.That(said).Contains("Door has no state called ajar.");
    }

    [Test]
    public async Task A_bare_name_two_states_share_must_be_named_by_its_chain()
    {
        var said = await Problems("""
            machine Door
                shut
                    on "push" -> locked
                    locked
                open
                    locked
            """);
        await Assert.That(said).Contains("Door has 2 states called locked (shut:locked, open:locked): name one by its chain.");

        var chained = await Problems("""
            machine Door
                shut
                    on "push" -> open:locked
                    locked
                open
                    locked
            """);
        await Assert.That(chained).IsEmpty();
    }

    [Test]
    public async Task A_state_name_with_a_colon_is_an_error()
    {
        var said = await Problems("""
            machine Door
                "shut:tight"
                open
            """);
        await Assert.That(said).Contains("A state's name can't hold a colon");
    }

    [Test]
    public async Task A_start_that_names_no_substate_is_an_error()
    {
        var said = await Problems("""
            machine Door
                start ajar
                shut
                open
            """);
        await Assert.That(said).Contains("Door starts in ajar, but has no state called ajar under it.");
    }

    [Test]
    public async Task A_move_without_an_arrow_or_target_says_how_to_write_one()
    {
        await Assert.That(await Problems("""
            machine Door
                shut
                    on "push" open
                open
            """)).Contains("Write a move as: on \"next\" -> station2");
        await Assert.That(await Problems("""
            machine Door
                shut
                    on "push" ->
                open
            """)).Contains("A move needs a state after its ->.");
    }

    [Test]
    public async Task Two_states_of_one_name_under_one_parent_is_an_error()
    {
        var said = await Problems("""
            machine Door
                shut
                shut
            """);
        await Assert.That(said).Contains("already has a state called shut.");
    }

    [Test]
    public async Task A_Change_of_a_machine_the_pipeline_lacks_is_an_error()
    {
        var said = await Problems("""
            machine Door
                shut
                open
            """, use: "Change Window name=\"front\"");
        await Assert.That(said).Contains("Window");
    }

    [Test]
    public async Task Unhandled_goes_on_the_machine_itself()
    {
        var said = await Problems("""
            machine Door
                shut
                    unhandled error
                open
            """);
        await Assert.That(said).Contains("unhandled goes on the machine itself, before its states.");
    }
}
