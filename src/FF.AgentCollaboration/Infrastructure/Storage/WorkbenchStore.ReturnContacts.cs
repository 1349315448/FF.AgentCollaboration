using System.Security.Cryptography;
using System.Text;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal void SetContactBinding(string remote, ContactBinding input) =>
        Atomic(() => new ReturnContactRepository(Db).SetContactBinding(remote, input));

    internal List<AdvertisedContact> AdvertisedContacts(string remote) =>
        ReadSnapshot(() => new ReturnContactRepository(Db).AdvertisedContacts(remote));

    internal string? SenderContactKey(string remote,string agent) =>
        ReadSnapshot(() => new ReturnContactRepository(Db).SenderContactKey(remote, agent));

    internal static string ScopedContactId(string scope, string key) =>
        PeerMailRepository.ScopedContactId(scope, key);

    internal void SyncContacts(string token, string node, IReadOnlyList<AdvertisedContact> contacts) =>
        Atomic(() => new ReturnContactRepository(Db).SyncContacts(token, node, contacts));

    internal List<ReturnContact> ReturnContacts(string? window=null) =>
        ReadSnapshot(() => new ReturnContactRepository(Db).ReturnContacts(window));

    internal void RemoveReturnContact(string window, string contactId) =>
        Atomic(() => new ReturnContactRepository(Db).RemoveReturnContact(window, contactId));

    internal void ContactsPublished(string remote,bool published) =>
        Atomic(() => new ReturnContactRepository(Db).ContactsPublished(remote, published));

    private InboxItem SendContactNotice(string grant, AgentWindow caller, ReturnContact contact, string body, string? document,
        string[] files,string? hint,string? replyPolicy) =>
        Atomic(() => new ReturnContactRepository(Db).SendContactNotice(grant, caller, contact, body, document, files, hint, replyPolicy));
}
