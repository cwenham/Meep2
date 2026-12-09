using Meep2.Raft;

namespace Meep2.Tests.Raft;

/// <summary>
/// A test of its own for each part where Raft implementations go wrong (raft.md, "Where implementations go wrong"),
/// with messages delivered by hand.
/// </summary>
public class RaftNodeTests
{
    private static Configuration Voters(params string[] ids) => new(ids.Select(id => new Member(id, MemberRole.Voter)));

    private static Func<string, RaftOptions> Options(bool preVote = true, bool checkQuorum = true, int chunk = 256 * 1024, bool unsafeNoOp = false) =>
        id => new RaftOptions
        {
            Id = id,
            Random = new Random(id.Length * 31 + id[^1]),
            PreVote = preVote,
            CheckQuorum = checkQuorum,
            SnapshotChunkBytes = chunk,
            UnsafeSkipNoOpRule = unsafeNoOp,
        };

    // ───── Saving before replying ─────

    [Test]
    public async Task A_vote_is_in_the_same_Ready_as_its_answer_and_must_be_synced_first()
    {
        var node = new RaftNode(Options()("b"), RaftStart.New(Voters("a", "b", "c")));
        node.Step(new RaftMessage(MessageKind.Vote, "a", "b", 1) { Transfer = true });
        var ready = node.TakeReady();
        await Assert.That(ready.HardState).IsEqualTo(new HardState(1, "a", 0));
        await Assert.That(ready.MustSync).IsTrue();
        await Assert.That(ready.Messages.Single().Kind).IsEqualTo(MessageKind.VoteResponse);
        await Assert.That(ready.Messages.Single().Reject).IsFalse();
    }

    [Test]
    public async Task Entries_are_in_the_same_Ready_as_their_acknowledgement_and_must_be_synced_first()
    {
        var node = new RaftNode(Options()("b"), RaftStart.New(Voters("a", "b", "c")));
        node.Step(new RaftMessage(MessageKind.Append, "a", "b", 1) { Index = 0, LogTerm = 0, Entries = [new Entry(1, 1, EntryKind.NoOp)] });
        var ready = node.TakeReady();
        await Assert.That(ready.Entries.Count).IsEqualTo(1);
        await Assert.That(ready.MustSync).IsTrue();
        await Assert.That(ready.Messages.Single(m => m.Kind == MessageKind.AppendResponse).Index).IsEqualTo(1);
    }

    [Test]
    public async Task A_leader_commits_its_own_entry_only_once_its_host_has_saved_it()
    {
        var node = new RaftNode(Options()("a"), RaftStart.New(Voters("a")));
        for (var i = 0; i < 400 && node.Role != RaftRole.Leader; i++)
            node.Tick();
        await Assert.That(node.Role).IsEqualTo(RaftRole.Leader);
        var first = node.TakeReady(); // the vote and the no-op
        await Assert.That(first.Entries.Count).IsEqualTo(1);
        await Assert.That(first.Committed).IsEmpty();
        node.Advance();
        var second = node.TakeReady();
        await Assert.That(second.Committed.Single().Kind).IsEqualTo(EntryKind.NoOp);
    }

    [Test]
    public async Task A_member_that_restarts_has_its_vote()
    {
        var group = new ScriptedGroup(Voters("a", "b", "c"), Options());
        group["b"].Step(new RaftMessage(MessageKind.Vote, "a", "b", 1) { Transfer = true });
        group.Pump("b");
        group.Restart("b");
        // c asks in the same term: b voted for a already, and remembers it.
        group["b"].Step(new RaftMessage(MessageKind.Vote, "c", "b", 1) { Transfer = true, Index = 5, LogTerm = 1 });
        group.Pump("b");
        await Assert.That(group.InFlight.Last(m => m.Kind == MessageKind.VoteResponse && m.To == "c").Reject).IsTrue();
    }

    // ───── PreVote and CheckQuorum ─────

    [Test]
    public async Task With_PreVote_a_member_cut_off_and_back_doesnt_raise_the_term_or_depose_the_leader()
    {
        var group = new ScriptedGroup(Voters("a", "b", "c"), Options());
        group.Elect("a");
        var term = group["a"].Term;
        group.TickAll(group["a"].ElectionTicks * 4, deliver: ScriptedGroup.Among("a", "b"));
        group.Drop(m => m.From == "c" || m.To == "c");
        await Assert.That(group["c"].Term).IsEqualTo(term);
        await Assert.That(group["c"].Role).IsEqualTo(RaftRole.PreCandidate);
        // Back: the leader keeps leading, in the same term.
        group.TickAll(group["a"].ElectionTicks, deliver: _ => true);
        await Assert.That(group["a"].Role).IsEqualTo(RaftRole.Leader);
        await Assert.That(group["a"].Term).IsEqualTo(term);
        await Assert.That(group["c"].Leader).IsEqualTo("a");
    }

    [Test]
    public async Task Without_PreVote_the_same_member_raises_the_term_and_forces_an_election()
    {
        var group = new ScriptedGroup(Voters("a", "b", "c"), Options(preVote: false));
        group.Elect("a");
        var term = group["a"].Term;
        group.TickAll(group["a"].ElectionTicks * 4, deliver: ScriptedGroup.Among("a", "b"));
        group.Drop(m => m.From == "c" || m.To == "c");
        await Assert.That(group["c"].Term).IsGreaterThan(term);
        group.TickAll(group["a"].ElectionTicks * 3, deliver: _ => true);
        await Assert.That(group["a"].Term).IsGreaterThan(term);
    }

    [Test]
    public async Task With_CheckQuorum_a_leader_cut_off_from_the_majority_steps_down_within_an_election_timeout()
    {
        var group = new ScriptedGroup(Voters("a", "b", "c"), Options());
        group.Elect("a");
        var ticks = 0;
        while (group["a"].Role == RaftRole.Leader && ticks < 10 * group["a"].ElectionTicks)
        {
            group.Tick("a");
            group.Drop(m => m.From == "a" || m.To == "a");
            ticks++;
        }
        await Assert.That(group["a"].Role).IsEqualTo(RaftRole.Follower);
        await Assert.That(ticks).IsLessThanOrEqualTo(2 * group["a"].ElectionTicks);
    }

    [Test]
    public async Task A_follower_hearing_from_its_leader_ignores_requests_for_votes()
    {
        var group = new ScriptedGroup(Voters("a", "b", "c"), Options());
        group.Elect("a");
        group.TickAll(group["a"].ElectionTicks, deliver: _ => true);
        var term = group["b"].Term;
        group["b"].Step(new RaftMessage(MessageKind.Vote, "c", "b", term + 1) { Index = 100, LogTerm = term });
        group.Pump("b");
        await Assert.That(group["b"].Term).IsEqualTo(term);
        await Assert.That(group.InFlight.Any(m => m.From == "b" && m.Kind == MessageKind.VoteResponse)).IsFalse();
    }

    // ───── Snapshots in pieces ─────

    [Test]
    public async Task A_follower_far_behind_gets_the_snapshot_in_pieces_through_loss_repeats_and_reordering()
    {
        var group = new ScriptedGroup(Voters("a", "b", "c"), Options(chunk: 8));
        group.Elect("a");
        for (var i = 1; i <= 30; i++)
        {
            group.Propose("a", i);
            group.Settle(ScriptedGroup.Among("a", "b"));
        }
        group.Drop(m => m.To == "c");
        group.Compact("a");
        await Assert.That(group["a"].SnapshotIndex).IsGreaterThan(30);
        var random = new Random(5);
        var pieces = 0;
        for (var round = 0; round < 2000 && group.Count("c") != group.Count("a"); round++)
        {
            group.Tick("a");
            // Lose a third of what goes to and from c, repeat some, and deliver the rest in a shuffled order.
            var going = group.InFlight.ToList();
            group.InFlight.Clear();
            foreach (var message in going.OrderBy(_ => random.Next()))
            {
                if (message.Kind == MessageKind.Snapshot)
                    pieces++;
                if ((message.To == "c" || message.From == "c") && random.Next(3) == 0)
                    continue;
                group.InFlight.Add(message);
                if (random.Next(5) == 0)
                    group.InFlight.Add(message);
            }
            group.Deliver();
        }
        await Assert.That(group.Count("c")).IsEqualTo(group.Count("a"));
        await Assert.That(group["c"].SnapshotIndex).IsEqualTo(group["a"].SnapshotIndex);
        await Assert.That(pieces).IsGreaterThan(5);
        // And it carries on from there, once the leader hears the last piece arrived.
        group.Propose("a", 100);
        group.TickAll(4 * group["a"].HeartbeatTicks, deliver: _ => true);
        await Assert.That(group.Count("c")).IsEqualTo(group.Count("a"));
    }

    // ───── One member at a time, and the no-op ─────

    // The scenario from Ongaro's post to raft-dev, 10 July 2015: S1 adds S5 and crashes before the change reaches the
    // others; S2 is elected and removes S1 at once; S1 comes back and, with its configuration of five, is elected by S4
    // and S5, overwriting S2's committed change.
    private static (ScriptedGroup Group, Proposed Removal) UpToTheRemoval(bool unsafeNoOp)
    {
        var group = new ScriptedGroup(Voters("S1", "S2", "S3", "S4"), Options(preVote: false, checkQuorum: false, unsafeNoOp: unsafeNoOp), others: ["S5"]);
        group.Elect("S1");
        // S1 adds S5; only S5 hears.
        group.Propose("S1", 0);
        group.Settle();
        var five = group["S1"].Configuration.With(new Member("S5", MemberRole.Voter));
        await_(group["S1"].ChangeMembers(five).Outcome == ProposeOutcome.Appended);
        group.Pump("S1");
        group.Settle(ScriptedGroup.Among("S1", "S5"));
        group.Drop(m => m.From == "S1" || m.To == "S1");
        // S2 is elected by S3 and S4, and removes S1 straight away.
        group.Elect("S2", deliver: m => ScriptedGroup.Among("S2", "S3", "S4")(m) && m.Kind is MessageKind.Vote or MessageKind.VoteResponse);
        var removal = group["S2"].ChangeMembers(group["S2"].Configuration.Without("S1"));
        group.Pump("S2");
        return (group, removal);

        static void await_(bool ok)
        {
            if (!ok)
                throw new InvalidOperationException("The scenario didn't go as planned.");
        }
    }

    [Test]
    public async Task Without_the_no_op_rule_a_committed_change_of_members_is_lost()
    {
        var (group, removal) = UpToTheRemoval(unsafeNoOp: true);
        await Assert.That(removal.Outcome).IsEqualTo(ProposeOutcome.Appended);
        group.Drop(m => m.To == "S4");
        group.Settle(ScriptedGroup.Among("S2", "S3"));
        var committed = group["S2"].Committed;
        await Assert.That(committed).IsGreaterThanOrEqualTo(removal.Index); // committed by S2 and S3, a majority of three
        // S1 comes back; S4 and S5 elect it.
        group.InFlight.Clear();
        group.Restart("S1");
        group.Tick("S1", 3 * group["S1"].ElectionTicks);
        group.Settle(m => ScriptedGroup.Among("S1", "S4", "S5")(m) && m.Kind is MessageKind.Vote or MessageKind.VoteResponse);
        group.Tick("S1", 3 * group["S1"].ElectionTicks);
        group.Settle(m => ScriptedGroup.Among("S1", "S4", "S5")(m) && m.Kind is MessageKind.Vote or MessageKind.VoteResponse);
        await Assert.That(group["S1"].Role).IsEqualTo(RaftRole.Leader);
        await Assert.That(group["S1"].TermAt(removal.Index)).IsNotEqualTo(removal.Term); // it leads without the committed entry
    }

    [Test]
    public async Task With_the_no_op_rule_the_change_waits_and_the_old_leader_cant_be_elected()
    {
        var (group, removal) = UpToTheRemoval(unsafeNoOp: false);
        await Assert.That(removal.Outcome).IsEqualTo(ProposeOutcome.Refused);
        // The no-op commits with S3 and S4, then the change may go.
        group.Settle(ScriptedGroup.Among("S2", "S3", "S4"));
        removal = group["S2"].ChangeMembers(group["S2"].Configuration.Without("S1"));
        group.Pump("S2");
        await Assert.That(removal.Outcome).IsEqualTo(ProposeOutcome.Appended);
        group.Settle(ScriptedGroup.Among("S2", "S3"));
        await Assert.That(group["S2"].Committed).IsGreaterThanOrEqualTo(removal.Index);
        group.InFlight.Clear();
        group.Restart("S1");
        for (var i = 0; i < 4; i++)
        {
            group.Tick("S1", 3 * group["S1"].ElectionTicks);
            group.Settle(m => ScriptedGroup.Among("S1", "S4", "S5")(m) && m.Kind is MessageKind.Vote or MessageKind.VoteResponse);
        }
        await Assert.That(group["S1"].Role).IsNotEqualTo(RaftRole.Leader);
    }

    [Test]
    public async Task Two_voters_at_once_are_refused()
    {
        var group = new ScriptedGroup(Voters("a", "b", "c"), Options());
        group.Elect("a");
        group.Settle();
        var two = group["a"].Configuration.With(new Member("d", MemberRole.Voter)).With(new Member("e", MemberRole.Voter));
        var proposed = group["a"].ChangeMembers(two);
        await Assert.That(proposed.Outcome).IsEqualTo(ProposeOutcome.Refused);
        await Assert.That(proposed.Why).Contains("one voter");
    }

    [Test]
    public async Task A_second_change_waits_for_the_first_to_commit()
    {
        var group = new ScriptedGroup(Voters("a", "b", "c"), Options(), others: ["d", "e"]);
        group.Elect("a");
        group.Settle();
        var first = group["a"].ChangeMembers(group["a"].Configuration.With(new Member("d", MemberRole.Learner)));
        var second = group["a"].ChangeMembers(group["a"].Configuration.With(new Member("e", MemberRole.Learner)));
        await Assert.That(first.Outcome).IsEqualTo(ProposeOutcome.Appended);
        await Assert.That(second.Outcome).IsEqualTo(ProposeOutcome.Refused);
        group.Pump();
        group.Settle();
        var third = group["a"].ChangeMembers(group["a"].Configuration.With(new Member("e", MemberRole.Learner)));
        await Assert.That(third.Outcome).IsEqualTo(ProposeOutcome.Appended);
    }

    [Test]
    public async Task A_leader_that_removes_itself_hands_over_and_steps_down()
    {
        var group = new ScriptedGroup(Voters("a", "b", "c"), Options());
        group.Elect("a");
        group.Settle();
        group["a"].ChangeMembers(group["a"].Configuration.Without("a"));
        group.Pump("a");
        group.Settle();
        await Assert.That(group["a"].Role).IsEqualTo(RaftRole.Follower);
        await Assert.That(group.Ids.Count(id => group[id].Role == RaftRole.Leader)).IsEqualTo(1);
        await Assert.That(group["b"].Leader ?? group["c"].Leader).IsNotEqualTo("a");
    }

    // ───── Retries applied once ─────

    [Test]
    public async Task A_proposal_sent_three_times_through_two_leaders_is_applied_once()
    {
        var group = new ScriptedGroup(Voters("a", "b", "c"), Options());
        group.Elect("a");
        group.Settle();
        var stamp = new ClientStamp(Guid.NewGuid(), 1, 0);
        group.Propose("a", 5, stamp);
        group.Settle();
        group.Propose("b", 5, stamp); // a follower sends it on to a
        group.Settle();
        group.Elect("c");
        group.Settle();
        group.Propose("c", 5, stamp);
        group.Settle();
        foreach (var id in group.Ids)
        {
            await Assert.That(group.Count(id)).IsEqualTo(5);
            var checks = group.Applied[id].Where(a => a.Entry.Client == stamp).Select(a => a.Check).ToList();
            await Assert.That(checks).IsEquivalentTo([SessionCheck.New, SessionCheck.Duplicate, SessionCheck.Duplicate]);
        }
    }

    [Test]
    public async Task Sessions_remember_results_until_acknowledged_and_through_a_snapshot()
    {
        var sessions = new ClientSessions(maxClients: 2);
        var client = Guid.NewGuid();
        await Assert.That(sessions.Check(new ClientStamp(client, 1, 0), out _)).IsEqualTo(SessionCheck.New);
        sessions.Record(new ClientStamp(client, 1, 0), 10, new byte[] { 7 });
        await Assert.That(sessions.Check(new ClientStamp(client, 1, 0), out var result)).IsEqualTo(SessionCheck.Duplicate);
        await Assert.That(result.ToArray()).IsEquivalentTo(new byte[] { 7 });
        sessions.Record(new ClientStamp(client, 2, 1), 11, new byte[] { 8 }); // the client has had 1's answer
        await Assert.That(sessions.Check(new ClientStamp(client, 1, 1), out _)).IsEqualTo(SessionCheck.Stale);
        var restored = new ClientSessions(maxClients: 2);
        restored.Restore(sessions.Save());
        await Assert.That(restored.Check(new ClientStamp(client, 2, 1), out var again)).IsEqualTo(SessionCheck.Duplicate);
        await Assert.That(again.ToArray()).IsEquivalentTo(new byte[] { 8 });
        // A client forgotten among newer ones is told its session expired, not applied again.
        restored.Record(new ClientStamp(Guid.NewGuid(), 1, 0), 12, default);
        restored.Record(new ClientStamp(Guid.NewGuid(), 1, 0), 13, default);
        await Assert.That(restored.Check(new ClientStamp(client, 3, 2), out _)).IsEqualTo(SessionCheck.Expired);
    }

    // ───── Reads ─────

    [Test]
    public async Task A_deposed_leader_that_doesnt_know_it_cant_serve_a_read()
    {
        var group = new ScriptedGroup(Voters("a", "b", "c"), Options());
        group.Elect("a");
        group.Settle();
        // a is cut off; b and c elect b, which commits a write.
        group.Elect("b", deliver: ScriptedGroup.Among("b", "c"));
        group.Propose("b", 9);
        group.Settle(ScriptedGroup.Among("b", "c"));
        await Assert.That(group.Count("b")).IsEqualTo(9);
        await Assert.That(group["a"].Role).IsEqualTo(RaftRole.Leader); // it doesn't know
        group["a"].Read(1);
        group.Pump("a");
        group.Settle(m => m.From == "a" || m.To == "a" ? false : ScriptedGroup.Among("b", "c")(m));
        await Assert.That(group.Reads["a"]).IsEmpty();
        // Through b, the read waits for the write's index.
        group["c"].Read(2);
        group.Pump("c");
        group.Settle(ScriptedGroup.Among("b", "c"));
        await Assert.That(group.Reads["c"].Single().Index).IsGreaterThanOrEqualTo(group["b"].Committed);
    }

    [Test]
    public async Task A_new_leader_serves_no_reads_until_its_no_op_is_committed()
    {
        var group = new ScriptedGroup(Voters("a", "b", "c"), Options());
        group.Elect("a", deliver: m => m.Kind is MessageKind.Vote or MessageKind.VoteResponse);
        group["a"].Read(1);
        group.Pump("a");
        group.Settle(m => m.Kind is MessageKind.Heartbeat or MessageKind.HeartbeatResponse);
        await Assert.That(group.Reads["a"]).IsEmpty();
        group.Settle();
        await Assert.That(group.Reads["a"].Single().Index).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task On_its_lease_a_leader_serves_reads_only_while_no_other_can_have_been_elected()
    {
        var lease = new Configuration(Voters("a", "b", "c").Members, new GroupTiming(200, 1000, Lease: true));
        var group = new ScriptedGroup(lease, Options());
        group.TickAll(group["a"].ElectionTicks); // past the start guard
        group.Elect("a");
        group.Settle();
        group.Tick("a", group["a"].HeartbeatTicks);
        group.Settle();
        // Cut off: reads at once, on the lease, for a while.
        group.Tick("a");
        group["a"].Read(1);
        group.Pump("a");
        await Assert.That(group.Reads["a"].Single().Index).IsGreaterThan(0);
        var e = group["a"].ElectionTicks;
        group.Tick("a", e);
        group.Drop(m => m.From == "a" || m.To == "a");
        group["a"].Read(2);
        group.Pump("a");
        await Assert.That(group.Reads["a"].Count).IsEqualTo(1); // the lease has run out
        // Meanwhile b and c can't elect a leader before their own election timeout has passed since a's last heartbeat.
        for (var i = 0; i < e - 1; i++)
        {
            group.Tick("b");
            group.Tick("c");
            group.Settle(ScriptedGroup.Among("b", "c"));
        }
        await Assert.That(group["b"].Role).IsNotEqualTo(RaftRole.Leader);
        await Assert.That(group["c"].Role).IsNotEqualTo(RaftRole.Leader);
    }

    // ───── The witness ─────

    [Test]
    public async Task A_witness_with_an_entry_the_other_voter_lacks_leads_then_hands_over()
    {
        var configuration = new Configuration([new Member("a", MemberRole.Voter), new Member("b", MemberRole.Voter), new Member("w", MemberRole.Witness)]);
        var group = new ScriptedGroup(configuration, Options());
        group.Elect("a");
        group.Settle();
        group.Propose("a", 4);
        group.Settle(ScriptedGroup.Among("a", "w")); // committed by a and the witness
        await Assert.That(group.Count("a")).IsEqualTo(4);
        group.InFlight.Clear();
        // a fails. b can't win: the witness's log is ahead of it.
        group["b"].Step(new RaftMessage(MessageKind.TimeoutNow, "a", "b", group["b"].Term));
        group.Pump("b");
        group.Settle(ScriptedGroup.Among("b", "w"));
        await Assert.That(group["b"].Role).IsNotEqualTo(RaftRole.Leader);
        // The witness waits longer, then leads, brings b up to date and hands over.
        for (var i = 0; i < 20 * group["w"].ElectionTicks && group["b"].Role != RaftRole.Leader; i++)
        {
            group.Tick("w");
            group.Tick("b");
            group.Settle(ScriptedGroup.Among("b", "w"));
        }
        await Assert.That(group["b"].Role).IsEqualTo(RaftRole.Leader);
        await Assert.That(group.Count("b")).IsEqualTo(4);
        await Assert.That(group["w"].Role).IsEqualTo(RaftRole.Follower);
    }

    [Test]
    public async Task A_learner_doesnt_vote_or_count_towards_a_majority()
    {
        var configuration = new Configuration([new Member("a", MemberRole.Voter), new Member("b", MemberRole.Voter), new Member("l", MemberRole.Learner)]);
        var group = new ScriptedGroup(configuration, Options());
        group.Elect("a");
        group.Settle();
        group.Propose("a", 3);
        group.Settle(ScriptedGroup.Among("a", "l"));
        await Assert.That(group.Count("a")).IsEqualTo(0); // a and the learner aren't a majority of a and b
        group.Settle();
        await Assert.That(group.Count("a")).IsEqualTo(3);
        await Assert.That(group.Count("l")).IsEqualTo(3);
        await Assert.That(group["l"].Promotable).IsFalse();
    }

    [Test]
    public async Task A_removed_member_hears_that_it_was_removed_then_is_let_go()
    {
        var group = new ScriptedGroup(Voters("A", "B", "C"));
        group.Elect("A");
        group.Settle();
        var removal = group["A"].ChangeMembers(group["A"].Configuration.Without("C"));
        group.Pump("A");
        await Assert.That(removal.Outcome).IsEqualTo(ProposeOutcome.Appended);
        group.Settle();
        group.TickAll(group["A"].HeartbeatTicks * 2);
        group.Settle();

        // C has the change, and knows it's committed, so a host waiting for it to apply its removal isn't left waiting.
        await Assert.That(group["C"].Committed).IsGreaterThanOrEqualTo(removal.Index);
        await Assert.That(group["C"].Configuration.Contains("C")).IsFalse();
        await Assert.That(group["C"].Promotable).IsFalse();
        // After an election timeout, the leader stops sending to it.
        group.TickAll(group["A"].ElectionTicks + 1);
        group.Settle();
        await Assert.That(group["A"].Followers.ContainsKey("C")).IsFalse();
        await Assert.That(group["A"].Role).IsEqualTo(RaftRole.Leader);
    }
}
