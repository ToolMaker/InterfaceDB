// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.Serialization;
using InterfaceDB.Contracts;

namespace InterfaceDB.Development.Samples.Designer;

public interface IReference
{
    [SearchIndex(SearchIndexMode.Exact)]
    int Number { get; set; }
}

[StorageAccess(StorageAccessMode.User)]
[StorageScope(VersionTag = "1.0.0")]
public interface IOrder : IStoredContract<IOrder>, IReference
{
    [StorageRelationship(typeof(IProduct), nameof(IProduct.Id), Name = "order-product")]
    [SearchIndex(SearchIndexMode.Exact)]
    int ProductId { get; set; }
    [SearchIndex] string Status { get; set; }
    [SearchIndex(SearchIndexMode.Range)] decimal Total { get; set; }
    string Currency { get; set; }
    List<OrderLine> Items { get; set; }
    [EncryptedStorageField] string? Notes { get; set; }
}

public sealed partial class OrderLine
{
    public string Description { get; set; } = "";
    public int Quantity { get; set; }
    public decimal Price { get; set; }
}

public sealed partial class Order : IOrder
{
    public int Number { get; set; }
    public int ProductId { get; set; }
    public string Status { get; set; } = "";
    public decimal Total { get; set; }
    public string Currency { get; set; } = "";
    public List<OrderLine> Items { get; set; } = [];
    public string? Notes { get; set; }
    [IgnoreDataMember] public IObjectEnvelope<IOrder>? Envelope { get; private set; }
}

[StorageAccess(StorageAccessMode.Shared)]
[StorageScope(VersionTag = "1.0.0")]
public interface IProduct : IStoredContract<IProduct>
{
    [SearchIndex(SearchIndexMode.Exact)] int Id { get; set; }
    [SearchIndex(SearchIndexMode.Prefix)] string Name { get; set; }
    decimal UnitPrice { get; set; }
    string Category { get; set; }
}

public sealed partial class Product : IProduct
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public decimal UnitPrice { get; set; }
    public string Category { get; set; } = "";
    [IgnoreDataMember] public IObjectEnvelope<IProduct>? Envelope { get; private set; }
}

[StorageAccess(StorageAccessMode.User)]
[StorageScope(VersionTag = "1.0.0")]
public interface IDelivery : IStoredContract<IDelivery>
{
    [StorageRelationship(typeof(IOrder), nameof(IOrder.Number), Name = "delivery-order")]
    [SearchIndex(SearchIndexMode.Exact)]
    int OrderNumber { get; set; }
    string Destination { get; set; }
    string Method { get; set; }
    [EncryptedStorageField] string? Instructions { get; set; }
}

public sealed partial class Delivery : IDelivery
{
    public int OrderNumber { get; set; }
    public string Destination { get; set; } = "";
    public string Method { get; set; } = "";
    public string? Instructions { get; set; }
    [IgnoreDataMember] public IObjectEnvelope<IDelivery>? Envelope { get; private set; }
}

[StorageAccess(StorageAccessMode.User)]
[StorageScope(VersionTag = "1.0.0")]
public interface ICartItem : IStoredContract<ICartItem>
{
    [StorageRelationship(typeof(IProduct), nameof(IProduct.Id), Name = "cart-product")]
    [SearchIndex(SearchIndexMode.Exact)] int ProductId { get; set; }
    string Name { get; set; }
    int Quantity { get; set; }
}

public sealed partial class CartItem : ICartItem
{
    public int ProductId { get; set; }
    public string Name { get; set; } = "";
    public int Quantity { get; set; }
    [IgnoreDataMember] public IObjectEnvelope<ICartItem>? Envelope { get; private set; }
}
