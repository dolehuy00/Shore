using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shore.Core.Identity;
using Shore.Engine.Api;
using Shore.Engine.Chat;
using Shore.Engine.Groups;
using Shore.Engine.Identity;
using Shore.Engine.Storage;

namespace Shore.Engine.Tests;

/// <summary>G7a (docs/24-group-e2e.md §3, §4): who is in an encrypted group, by its owners' commands alone, and its keys.</summary>
public sealed class GroupKeysTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ───────────── The commands ─────────────

    [Fact]
    public void The_commands_say_who_is_in_the_group_and_when_a_key_is_no_longer_good()
    {
        using var huy = new Person();
        using var mai = new Person();
        using var tuan = new Person();
        using var lan = new Person();
        (GroupChain chain, string id) = Start(huy);
        Assert.Equal((id, true), (GroupChain.IdOf(huy.Sign("", GroupCommandKinds.Create, "", text: "QA")), chain.Members.SetEquals([huy.Id])));

        // Joining takes no new key while newcomers may read what was written before.
        chain = Next(chain, id, huy, GroupCommandKinds.Approve, mai);
        chain = Next(chain, id, huy, GroupCommandKinds.Invite, tuan);
        Assert.True(chain.IsGood(0));
        Assert.True(chain.MayHave(0).SetEquals([huy.Id, mai.Id, tuan.Id]));

        // A co-owner removes; the key from before is no longer good, and those who left it behind may not have the next.
        chain = Next(chain, id, huy, GroupCommandKinds.AddOwner, mai);
        chain = Next(chain, id, mai, GroupCommandKinds.Remove, tuan);
        int removed = chain.Length - 1;
        Assert.False(chain.IsGood(removed - 1));
        Assert.True(chain.IsGood(removed));
        Assert.Contains(tuan.Id, chain.MayHave(0));
        Assert.DoesNotContain(tuan.Id, chain.MayHave(removed));

        // Let in again, he may have today's key, not only by the list looking the same as before he was gone.
        chain = Next(chain, id, huy, GroupCommandKinds.Approve, tuan);
        Assert.False(chain.IsGood(removed - 1));

        // From here on newcomers read only what is new: each takes a new key, without the one before.
        chain = Next(chain, id, huy, GroupCommandKinds.History, text: "join");
        Assert.True(chain.IsGood(removed));
        chain = Next(chain, id, huy, GroupCommandKinds.Approve, lan);
        Assert.False(chain.IsGood(removed));
        Assert.Equal(chain.Length - 1, chain.CutAt);
        Assert.DoesNotContain(lan.Id, chain.MayHave(removed));

        // A co-owner leaving, by her own signature, is no longer one.
        chain = Next(chain, id, mai, GroupCommandKinds.Leave);
        Assert.Equal([huy.Id], chain.Owners);
        Assert.DoesNotContain(mai.Id, chain.Members);
        Assert.True(chain.WasMember(mai.Id));
    }

    [Fact]
    public void A_command_its_author_may_not_give_or_out_of_its_place_is_not_taken()
    {
        using var huy = new Person();
        using var mai = new Person();
        using var spy = new Person();
        (GroupChain chain, string id) = Start(huy);
        GroupChain before = chain;
        chain = Next(chain, id, huy, GroupCommandKinds.Approve, mai);

        // A member lets someone in; someone lets themselves in.
        Assert.Null(chain.Add(mai.Sign(id, GroupCommandKinds.Approve, chain.Head, spy.Id)));
        Assert.Null(chain.Add(spy.Sign(id, GroupCommandKinds.Approve, chain.Head, spy.Id)));
        // Signed by the owner, but changed after, for another group, not chained, or following another command.
        GroupCommandBody approve = huy.Sign(id, GroupCommandKinds.Approve, chain.Head, spy.Id);
        Assert.NotNull(chain.Add(approve));
        Assert.Null(chain.Add(approve with { Target = huy.Id.Value }));
        Assert.Null(chain.Add(huy.Sign(new string('a', 32), GroupCommandKinds.Approve, chain.Head, spy.Id)));
        Assert.Null(chain.Add(huy.Sign(id, GroupCommandKinds.Approve, null, spy.Id)));
        Assert.Null(before.Add(approve));
        // The owner stays; a co-owner removes neither them nor another co-owner.
        chain = Next(chain, id, huy, GroupCommandKinds.AddOwner, mai);
        Assert.Null(chain.Add(mai.Sign(id, GroupCommandKinds.Remove, chain.Head, huy.Id)));
        Assert.Null(chain.Add(mai.Sign(id, GroupCommandKinds.Close, chain.Head)));
        Assert.Null(chain.Add(huy.Sign(id, GroupCommandKinds.Leave, chain.Head)));

        // Another's group cannot be passed for this one: the id is its first command.
        Assert.Null(GroupChain.Start(id, spy.Sign("", GroupCommandKinds.Create, "", text: "QA")));
    }

    [Fact]
    public void A_key_opens_only_for_whom_it_was_sealed_and_only_when_it_is_the_right_one()
    {
        using var mai = new Person();
        using var spy = new Person();
        string id = new('a', 32);
        byte[] key = RandomNumberGenerator.GetBytes(GroupKeyCrypto.KeyBytes);
        byte[] commit = GroupKeyCrypto.Commit(id, 2, key);
        GroupKeyWrap wrap = GroupKeyCrypto.Wrap(id, 2, key, mai.Id, mai.Encryption.Card);

        Assert.Equal(key, GroupKeyCrypto.Unwrap(mai.Encryption, id, 2, commit, wrap));
        Assert.Null(GroupKeyCrypto.Unwrap(spy.Encryption, id, 2, commit, wrap));
        Assert.Null(GroupKeyCrypto.Unwrap(mai.Encryption, id, 3, commit, wrap));
        // Another key sealed for her, by anyone, is not the one the epoch's author signed for.
        GroupKeyWrap other = GroupKeyCrypto.Wrap(id, 2, RandomNumberGenerator.GetBytes(GroupKeyCrypto.KeyBytes), mai.Id, mai.Encryption.Card);
        Assert.Null(GroupKeyCrypto.Unwrap(mai.Encryption, id, 2, commit, other));
        Assert.Null(GroupKeyCrypto.Unwrap(mai.Encryption, id, 2, commit, wrap with { Ephemeral = [1, 2, 3] }));

        byte[] next = RandomNumberGenerator.GetBytes(GroupKeyCrypto.KeyBytes);
        byte[] previous = GroupKeyCrypto.SealPrevious(id, 3, next, key);
        Assert.Equal(key, GroupKeyCrypto.OpenPrevious(id, 3, next, previous, commit));
        Assert.Null(GroupKeyCrypto.OpenPrevious(id, 3, key, previous, commit));

        Assert.True(GroupChatSignature.VerifyCard(mai.Id, mai.Encryption.Card));
        Assert.False(GroupChatSignature.VerifyCard(mai.Id, spy.Encryption.Card));
        Assert.False(GroupChatSignature.VerifyCard(mai.Id, mai.Encryption.Card with { EncryptionKey = spy.Encryption.Card.EncryptionKey }));
    }

    // ───────────── Through a server ─────────────

    [Fact]
    public async Task Members_have_the_key_and_the_server_does_not()
    {
        await using Nodes n = await Nodes.StartAsync();
        Group group = await n.CreateAsync();
        await n.JoinAsync(n.Mai, group);

        GroupKey key = await KeyAsync(n.Owner, group);
        GroupKey hers = await KeyAsync(n.Mai, group);

        Assert.Equal((1, 1), (key.Epoch, hers.Epoch));
        Assert.Equal(key.Secret, hers.Secret);
        Assert.True(n.Mai.GroupStore.Get(group.Id) is { Encrypted: true, IsOnServer: true });
        Assert.Equal(["Huy", "Mai"], n.Mai.GroupStore.Get(group.Id)!.People.Select(m => m.Name));
        Assert.Equal(GroupKeyStatus.Ready, n.Mai.Get<GroupKeys>().GetStatus(group.Id));

        // Nothing the server keeps opens with its own key.
        var kept = n.Server.Get<GroupKeyStore>();
        GroupEpochBody epoch = Assert.Single(await kept.GetEpochsAsync(group.Id));
        GroupKeyWrap wrap = (await kept.GetWrapsAsync(group.Id, n.Mai.Id))[1];
        Assert.Null(GroupKeyCrypto.Unwrap(n.Server.Get<ShoreEngine>().EncryptionKey, group.Id, 1, epoch.Commit, wrap));

        // Until messages and files are encrypted, none go there.
        Assert.False(n.Mai.GroupStore.CanChat(group.Id));
        Assert.False(n.Server.GroupStore.CanChat(group.Id));
    }

    [Fact]
    public async Task Someone_removed_does_not_get_the_next_key_and_the_others_do()
    {
        await using Nodes n = await Nodes.StartAsync();
        Group group = await n.CreateAsync();
        await n.JoinAsync(n.Mai, group);
        await n.JoinAsync(n.Tuan, group);
        GroupKey first = await KeyAsync(n.Tuan, group);

        await n.Owner.Groups.RemoveMemberAsync(group.Id, n.Tuan.Id);

        GroupKey second = await KeyAsync(n.Owner, group);
        Assert.Equal(2, second.Epoch);
        Assert.NotEqual(first.Secret, second.Secret);
        await WaitUntil(async () => (await KeyOfAsync(n.Mai, group, 2))?.SequenceEqual(second.Secret) == true);
        Assert.Equal(first.Secret, await KeyOfAsync(n.Mai, group, 1));
        var kept = n.Server.Get<GroupKeyStore>();
        Assert.Equal([1], (await kept.GetWrapsAsync(group.Id, n.Tuan.Id)).Keys);
        Assert.Null(await n.Server.Get<GroupServerKeys>().GetAsync(n.Tuan.Id, group.Id, 0, 1));

        // Let in again, he has that key, and goes on from the commands he knew.
        await WaitUntil(() => n.Tuan.GroupStore.Get(group.Id) is null);
        await n.JoinAsync(n.Tuan, group);
        Assert.Equal(second.Secret, (await KeyAsync(n.Tuan, group)).Secret);
    }

    [Fact]
    public async Task Who_leaves_signs_it_and_whoever_writes_next_makes_the_new_key()
    {
        await using Nodes n = await Nodes.StartAsync();
        Group group = await n.CreateAsync();
        await n.JoinAsync(n.Mai, group);
        await n.JoinAsync(n.Tuan, group);

        await n.Tuan.Groups.LeaveAsync(group.Id);

        Assert.False(n.Server.GroupStore.IsMember(group.Id, n.Tuan.Id));
        await WaitUntil(() => !n.Mai.GroupStore.IsMember(group.Id, n.Tuan.Id));
        GroupKey made = await KeyAsync(n.Mai, group);
        Assert.Equal(2, made.Epoch);
        await WaitUntil(async () => (await KeyOfAsync(n.Owner, group, 2))?.SequenceEqual(made.Secret) == true);
        Assert.Equal(GroupKeyStatus.Ready, n.Owner.Get<GroupKeys>().GetStatus(group.Id));
    }

    [Fact]
    public async Task Who_is_invited_can_read_on_joining_with_no_member_online()
    {
        await using Nodes n = await Nodes.StartAsync();
        Group group = await n.CreateAsync();
        await n.Owner.Groups.InviteAsync(group.Id, n.Tuan.Id, "Tuấn", "PC", Ct);
        GroupKey key = await KeyAsync(n.Owner, group);
        GroupInvitation invitation = Assert.Single(n.Tuan.Groups.GetInvitations());
        Assert.True(invitation.Encrypted);
        await n.Owner.DisposeAsync();

        await n.Tuan.Groups.AcceptInvitationAsync(invitation, Ct);

        await WaitUntil(() => n.Tuan.GroupStore.Get(group.Id) is { Role: GroupRole.Member, Encrypted: true });
        Assert.Equal(key.Secret, (await KeyAsync(n.Tuan, group)).Secret);
    }

    [Fact]
    public async Task With_only_new_messages_for_newcomers_the_old_key_stays_with_those_who_had_it()
    {
        await using Nodes n = await Nodes.StartAsync();
        Group group = await n.CreateAsync();
        await n.JoinAsync(n.Mai, group);
        GroupKey first = await KeyAsync(n.Mai, group);
        await n.Owner.Groups.SetNewFromJoinAsync(group.Id, true);

        await n.JoinAsync(n.Tuan, group);

        GroupKey second = await KeyAsync(n.Tuan, group);
        Assert.Equal(2, second.Epoch);
        Assert.Null(await KeyOfAsync(n.Tuan, group, 1));
        await WaitUntil(async () => (await KeyOfAsync(n.Mai, group, 2))?.SequenceEqual(second.Secret) == true);

        // Mai, starting again, gets both: nothing in the new one leads to the old one, so she has her own of each.
        GroupKeys again = Fresh(n.Mai);
        await again.SyncAsync(group.Id, group.HostId, Ct);
        Assert.Equal(first.Secret, await again.FindKeyAsync(group.Id, 1));
        Assert.Equal(second.Secret, await again.FindKeyAsync(group.Id, 2));
    }

    [Fact]
    public async Task A_member_without_the_key_gets_it_from_another()
    {
        await using Nodes n = await Nodes.StartAsync();
        Group group = await n.CreateAsync();
        await n.JoinAsync(n.Mai, group);
        GroupKey key = await KeyAsync(n.Owner, group);
        await using (SqliteConnection connection = await n.Server.Get<SqliteDatabase>().OpenAsync(Ct))
        {
            await connection.ExecuteAsync("DELETE FROM GroupKeyWraps WHERE DeviceId = @mai;", new { mai = n.Mai.Id.Value });
        }

        GroupKeys mai = Fresh(n.Mai);
        await mai.SyncAsync(group.Id, group.HostId, Ct);
        Assert.Equal(GroupKeyStatus.NoKey, mai.GetStatus(group.Id));
        Assert.Null(await mai.GetKeyAsync(group.Id, group.HostId, Ct));

        await n.Owner.Get<GroupKeys>().SyncAsync(group.Id, group.HostId, Ct);

        await mai.SyncAsync(group.Id, group.HostId, Ct);
        Assert.Equal(key.Secret, (await mai.GetKeyAsync(group.Id, group.HostId, Ct))!.Secret);
    }

    [Fact]
    public async Task Two_owners_at_the_same_time_both_get_through()
    {
        await using Nodes n = await Nodes.StartAsync();
        Group group = await n.CreateAsync();
        await n.JoinAsync(n.Mai, group);
        await n.JoinAsync(n.Tuan, group);
        await n.Owner.Groups.AddCoOwnerAsync(group.Id, n.Mai.Id);
        await WaitUntil(() => n.Mai.Groups.CanManage(group.Id));

        await Task.WhenAll(
            n.Owner.Groups.RemoveMemberAsync(group.Id, n.Tuan.Id), n.Mai.Groups.RenameAsync(group.Id, "QA 2"), n.Owner.Groups.SetNewFromJoinAsync(group.Id, true));

        await WaitUntil(() => new[] { n.Owner, n.Mai }.All(m =>
            m.GroupStore.Get(group.Id) is { Name: "QA 2", NewFromJoin: true } known && !known.Contains(n.Tuan.Id)));
        await WaitUntil(async () => await KeyOfAsync(n.Owner, group, 2) is { } a && await KeyOfAsync(n.Mai, group, 2) is { } b && a.SequenceEqual(b));
    }

    // ───────────── A server that lies ─────────────

    [Fact]
    public async Task Someone_the_server_puts_in_the_group_is_not_in_it_and_gets_no_key()
    {
        await using Nodes n = await Nodes.StartAsync();
        Group group = await n.CreateAsync();
        await n.JoinAsync(n.Mai, group);
        Group kept = n.Server.GroupStore.Get(group.Id)!;
        await n.Server.GroupStore.SaveAsync(kept with { Members = [.. kept.Members, new GroupMember(n.Tuan.Id, "Tuấn", false)] }, Ct);

        // Any command makes the server tell its list again.
        await n.Owner.Groups.RenameAsync(group.Id, "QA 2");

        await WaitUntil(() => n.Mai.GroupStore.Get(group.Id)?.Name == "QA 2" && n.Mai.Get<GroupKeys>().GetStatus(group.Id) == GroupKeyStatus.Tampered);
        Assert.False(n.Mai.GroupStore.IsMember(group.Id, n.Tuan.Id));
        Assert.Null(await n.Mai.Get<GroupKeys>().GetKeyAsync(group.Id, group.HostId, Ct));
        Assert.Empty(await n.Server.Get<GroupKeyStore>().GetWrapsAsync(group.Id, n.Tuan.Id));
    }

    [Fact]
    public async Task What_the_server_hides_swaps_or_makes_up_is_noticed()
    {
        await using Nodes n = await Nodes.StartAsync();
        Group group = await n.CreateAsync();
        await n.JoinAsync(n.Mai, group);
        await n.JoinAsync(n.Tuan, group);
        await n.Owner.Groups.RemoveMemberAsync(group.Id, n.Tuan.Id);
        await KeyAsync(n.Owner, group);
        GroupKeysResponse all = (await n.Server.Get<GroupServerKeys>().GetAsync(n.Mai.Id, group.Id, 0, 1))!;
        Assert.Equal((4, 2), (all.Length, all.Epochs.Count));

        // Each on a device that knows nothing of the group yet, so nothing but the answer itself gives it away.
        Assert.True(await TakenAsync(all));
        // Tuấn's removal, hidden: the key made after it names it.
        Assert.False(await TakenAsync(all with { Commands = [.. all.Commands.SkipLast(1)], Length = 3 }));
        Assert.False(await TakenAsync(all with { Commands = [.. all.Commands.SkipLast(1)] }));
        // A card of the server's own making in Mai's name.
        KeyCard card = all.Cards.First(c => DeviceId.FromSubjectPublicKeyInfo(c.DeviceKey) == n.Owner.Id);
        KeyCard forged = card with { EncryptionKey = n.Server.Get<ShoreEngine>().EncryptionKey.Card.EncryptionKey };
        Assert.False(await TakenAsync(all with { Cards = [.. all.Cards.Where(c => c != card), forged] }));
        // A key of someone who is not in the group, and one left out.
        using var spy = new Person();
        Assert.False(await TakenAsync(all with { Epochs = [all.Epochs[0], spy.Sign(group.Id, all.Epochs[1])] }));
        Assert.False(await TakenAsync(all with { Epochs = [all.Epochs[1]] }));

        // Someone who knew of the removal is not taken back to before it, not even after starting again.
        GroupKeys mai = Fresh(n.Mai);
        await WaitUntil(async () => (await n.Mai.Get<GroupKeys>().GetChainAsync(group.Id))?.Length == 4);
        Assert.False(await mai.TakeAsync(group.Id, new GroupKeysResponse(3, [], all.Cards, [all.Epochs[0]], [])));

        async Task<bool> TakenAsync(GroupKeysResponse answer)
        {
            using var folder = new TempAppFolder();
            var database = new SqliteDatabase(folder.Paths);
            await new MigrationRunner(database, NullLogger<MigrationRunner>.Instance).MigrateAsync(Ct);
            using var keys = new GroupKeys(
                new GroupKeyStore(database, TimeProvider.System), n.Mai.GroupStore, n.Mai.Client, n.Mai.Get<ShoreEngine>(), NullLogger<GroupKeys>.Instance);
            bool taken = await keys.TakeAsync(group.Id, answer);
            Assert.Equal(taken ? GroupKeyStatus.Ready : GroupKeyStatus.Tampered, keys.GetStatus(group.Id));
            return taken;
        }
    }

    // ───────────── Helpers ─────────────

    private static (GroupChain Chain, string Id) Start(Person owner)
    {
        GroupCommandBody create = owner.Sign("", GroupCommandKinds.Create, "", text: "QA");
        string id = GroupChain.IdOf(create);
        return (GroupChain.Start(id, create)!, id);
    }

    private static GroupChain Next(GroupChain chain, string id, Person author, string kind, Person? target = null, string? text = null)
    {
        GroupChain? next = chain.Add(author.Sign(id, kind, chain.Head, target?.Id, text));
        Assert.NotNull(next);
        return next;
    }

    private static async Task<GroupKey> KeyAsync(TestNode node, Group group)
    {
        GroupKey? key = null;
        await WaitUntil(async () => (key = await node.Get<GroupKeys>().GetKeyAsync(group.Id, group.HostId, Ct)) is not null);
        return key!;
    }

    private static Task<byte[]?> KeyOfAsync(TestNode node, Group group, int epoch) => node.Get<GroupKeys>().FindKeyAsync(group.Id, epoch);

    /// <summary>As after a start: only what is on disk.</summary>
    private static GroupKeys Fresh(TestNode node) =>
        new(node.Get<GroupKeyStore>(), node.GroupStore, node.Client, node.Get<ShoreEngine>(), NullLogger<GroupKeys>.Instance);

    private static Task WaitUntil(Func<bool> condition) => WaitUntil(() => Task.FromResult(condition()));

    private static async Task WaitUntil(Func<Task<bool>> condition)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met within 15s.");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>A device key and encryption key, without a device.</summary>
    private sealed class Person : IDisposable
    {
        private readonly TempAppFolder folder = new();
        private readonly DeviceIdentity identity = new(CertificateFactory.CreateDeviceCertificate(DateTimeOffset.UtcNow));

        public Person() =>
            Encryption = new EncryptionKeyStore(folder.Paths, new XorSecretProtector(), TimeProvider.System, NullLogger<EncryptionKeyStore>.Instance).LoadOrCreate(identity);

        public DeviceId Id => identity.DeviceId;

        public DeviceEncryptionKey Encryption { get; }

        public GroupCommandBody Sign(string groupId, string kind, string? prev, DeviceId? target = null, string? text = null)
        {
            var command = new GroupCommandBody(kind, target?.Value, text, 1, identity.Certificate.PublicKey.ExportSubjectPublicKeyInfo(), [], Prev: prev);
            using ECDsa key = identity.Certificate.GetECDsaPrivateKey()!;
            return command with { Sig = GroupChatSignature.SignCommand(key, groupId, Id, command) };
        }

        public GroupEpochBody Sign(string groupId, GroupEpochBody epoch)
        {
            epoch = epoch with { Key = identity.Certificate.PublicKey.ExportSubjectPublicKeyInfo() };
            using ECDsa key = identity.Certificate.GetECDsaPrivateKey()!;
            return epoch with { Sig = GroupChatSignature.SignEpoch(key, groupId, epoch) };
        }

        public void Dispose()
        {
            Encryption.Dispose();
            identity.Dispose();
            folder.Dispose();
        }
    }

    private sealed class Nodes(TestNode server, TestNode owner, TestNode mai, TestNode tuan) : IAsyncDisposable
    {
        public TestNode Server => server;

        public TestNode Owner => owner;

        public TestNode Mai => mai;

        public TestNode Tuan => tuan;

        public static async Task<Nodes> StartAsync()
        {
            TestNode[] all = await Task.WhenAll(
                TestNode.StartAsync("Máy chủ", services: s => s.AddSingleton(new EngineOptions { IsGroupServer = true })),
                TestNode.StartAsync("Huy"), TestNode.StartAsync("Mai"), TestNode.StartAsync("Tuấn"));
            foreach (TestNode node in all)
            {
                foreach (TestNode other in all.Where(o => o != node))
                {
                    node.Sees(other);
                }
            }

            return new Nodes(all[0], all[1], all[2], all[3]);
        }

        public Task<Group> CreateAsync() => owner.Groups.CreateOnServerAsync(server.Id, null, "QA", encrypted: true, Ct);

        public async Task JoinAsync(TestNode member, Group group)
        {
            await member.Groups.RequestJoinAsync(group.HostId, group.Id, group.Name, null, Ct);
            await WaitUntil(() => owner.Groups.GetRequests(group.Id).Any(r => r.PeerId == member.Id));
            await owner.Groups.ApproveAsync(group.Id, member.Id);
            await WaitUntil(() => member.GroupStore.Get(group.Id) is { Role: GroupRole.Member });
        }

        public async ValueTask DisposeAsync()
        {
            await Task.WhenAll(new[] { tuan, mai, server }.Select(n => n.DisposeAsync().AsTask()));
            try
            {
                await owner.DisposeAsync();
            }
            catch (ObjectDisposedException)
            {
                // One test turns the owner off itself.
            }
        }
    }
}
