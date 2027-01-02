// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text.Json;
using InterfaceDB.Development.Samples.Designer;

namespace InterfaceDB.Development.Tests.Tools.Designer;

[TestClass]
public sealed class SampleWorkspaceTests
{
    internal static string Scratch => Path.Combine(OperatingSystem.IsWindows() && !Path.GetTempPath().StartsWith(@"C:\Temp\", StringComparison.OrdinalIgnoreCase)
        ? @"C:\Temp" : Path.GetTempPath(), "InterfaceDB-Studio-Tests");

    [TestMethod]
    public async Task IsolatedWorkspace_ReadsFourRealProviders_AndDisposesItsData()
    {
        var parent = Path.Combine(Scratch, Guid.NewGuid().ToString("N"));
        await using (var sample = await SampleWorkspace.OpenAsync(parent))
        {
            var catalogue = await sample.Client.GetCatalogueAsync();
            Assert.AreEqual(4, catalogue.Contracts.Length);
            Assert.AreEqual(3, catalogue.Links.Length);
            var cart = catalogue.Contracts.Single(c => c.Alias == "shopping-cart");
            Assert.AreEqual("Memory", cart.Storage);
            Assert.AreEqual("User", cart.Access);
            Assert.AreEqual(3, (await sample.Client.ReadPageAsync(cart.Alias, 0)).Rows.Length);
            var orders = catalogue.Contracts.Single(c => c.Alias == "orders");
            Assert.AreEqual("SegmentCore", orders.Storage);
            Assert.AreEqual("User", orders.Access);
            Assert.IsTrue(orders.Implementations.Contains("Order"));
            Assert.IsTrue(orders.BaseInterfaces.Contains("IReference"));
            Assert.IsTrue(orders.Fields.Single(f => f.Name == "Notes").Encrypted);
            Assert.IsFalse(orders.Fields.Single(f => f.Name == "Notes").Visible);
            Assert.IsFalse(orders.Fields.Any(f => f.Name == "Envelope"));
            var first = await sample.Client.ReadPageAsync("orders", 0);
            Assert.AreEqual(20, first.Rows.Length);
            Assert.AreEqual(20, first.NextOffset);
            Assert.IsFalse(JsonSerializer.Serialize(first).Contains("Sample confidential note"));
            Assert.IsTrue(first.Rows.All(r => r.Cells.Single(c => c.Name == "Notes").Value == "Encrypted"));
            Assert.IsTrue(first.Rows.All(r => r.Cells.Single(c => c.Name == "Items").Members![0].Members!.Length == 3));
            var second = await sample.Client.ReadPageAsync("orders", 20);
            var last = await sample.Client.ReadPageAsync("orders", 40);
            Assert.AreEqual(40, second.NextOffset);
            Assert.IsNull(last.NextOffset);
            Assert.AreEqual(45, first.Rows.Concat(second.Rows).Concat(last.Rows)
                .Select(r => r.Cells.Single(c => c.Name == "Number").Value).Distinct().Count());
            Assert.AreEqual("Atlas", catalogue.Contracts.Single(c => c.Alias == "products").Storage);
            Assert.AreEqual(5, (await sample.Client.ReadPageAsync("products", 0)).Rows.Length);
            Assert.AreEqual("File", catalogue.Contracts.Single(c => c.Alias == "deliveries").Storage);
            Assert.AreEqual(11, (await sample.Client.ReadPageAsync("deliveries", 0)).Rows.Length);
        }
        Assert.IsFalse(Directory.EnumerateFileSystemEntries(parent).Any());
        Directory.Delete(parent);
    }
}
