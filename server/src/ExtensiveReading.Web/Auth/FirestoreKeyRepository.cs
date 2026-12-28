using ExtensiveReading.Data;
using System.Xml.Linq;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace ExtensiveReading.Web.Auth;

/// <summary>Keeps the keys that sign cookies, so people stay signed in when Cloud Run starts a new instance.</summary>
public sealed class FirestoreKeyRepository(FirestoreDb db) : IXmlRepository
{
    private CollectionReference Keys => db.Collection(DbPaths.DataProtectionKeys);

    public IReadOnlyCollection<XElement> GetAllElements() =>
        [.. Task.Run(() => Keys.GetSnapshotAsync()).GetAwaiter().GetResult().Documents.Select(d => XElement.Parse(d.GetValue<string>("xml")))];

    public void StoreElement(XElement element, string friendlyName) =>
        Task.Run(() => Keys.Document(friendlyName).SetAsync(new { xml = element.ToString(SaveOptions.DisableFormatting) })).GetAwaiter().GetResult();
}
