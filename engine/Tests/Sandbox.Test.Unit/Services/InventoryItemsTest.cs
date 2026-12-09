using Sandbox.Services;
using System;

namespace ServicesTests;

/// <summary>
/// Reading the items Steam's inventory result writes as json.
/// </summary>
[TestClass]
public class InventoryItemsTest
{
	/// <summary>
	/// Every field comes through, item ids past long's range keep their value, and acquired reads as UTC.
	/// </summary>
	[TestMethod]
	public void ReadsItems()
	{
		var items = Inventory.ParseItems( """
			[
				{ "ItemId": 18446744073709551000, "DefinitionId": 123, "Quantity": 3, "Flags": 257, "Acquired": "2023-12-13T12:22:25Z" },
				{ "ItemId": 5, "DefinitionId": 7 }
			]
			""" );

		Assert.AreEqual( 2, items.Length );
		Assert.AreEqual( 18446744073709551000ul, items[0].ItemId );
		Assert.AreEqual( 123, items[0].DefinitionId );

		var item = new Inventory.Item( items[0] );
		Assert.AreEqual( 3, item.Quantity );
		Assert.AreEqual( Inventory.ItemFlags.NoTrade | Inventory.ItemFlags.Removed, item.Flags );
		Assert.AreEqual( new DateTime( 2023, 12, 13, 12, 22, 25, DateTimeKind.Utc ), item.Acquired );
		Assert.AreEqual( DateTimeKind.Utc, item.Acquired.Value.Kind );

		Assert.IsNull( new Inventory.Item( items[1] ).Acquired, "No acquired time" );
	}

	/// <summary>
	/// An empty result, or one Steam wrote nothing for, reads as no items.
	/// </summary>
	[TestMethod]
	public void ReadsNothing()
	{
		Assert.AreEqual( 0, Inventory.ParseItems( "[]" ).Length );
		Assert.AreEqual( 0, Inventory.ParseItems( "" ).Length );
		Assert.AreEqual( 0, Inventory.ParseItems( null ).Length );
	}
}
