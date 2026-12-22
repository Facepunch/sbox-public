using System.Threading;

namespace Sandbox.Services;

/// <summary>
/// One item in a Steam inventory result, as <c>Steam::Inventory::Result::GetItemsJson</c> writes it.
/// </summary>
internal sealed class InventoryItem
{
	public ulong ItemId { get; set; }
	public int DefinitionId { get; set; }
	public int Quantity { get; set; }
	public Inventory.ItemFlags Flags { get; set; }

	/// <summary>
	/// When it came into the inventory, in UTC. Null if Steam didn't say.
	/// </summary>
	public DateTime? Acquired { get; set; }
}

public static partial class Inventory
{
	/// <summary>
	/// Steam's flags on an inventory item.
	/// </summary>
	[Flags]
	public enum ItemFlags
	{
		None = 0,

		/// <summary>
		/// Can't be traded or sold.
		/// </summary>
		NoTrade = 1 << 0,

		/// <summary>
		/// Gone from the inventory, e.g. traded away or deleted.
		/// </summary>
		Removed = 1 << 8,

		/// <summary>
		/// Used up by consuming it.
		/// </summary>
		Consumed = 1 << 9,
	}

	/// <summary>
	/// Describes a type of item that can be in the inventory
	/// </summary>
	public sealed class Item
	{
		public ulong ItemId { get; private set; }
		public int DefinitionId { get; private set; }

		/// <summary>
		/// When this item came into the inventory, in UTC. Null if Steam didn't say.
		/// </summary>
		public DateTime? Acquired { get; private set; }

		/// <summary>
		/// How many are in this stack.
		/// </summary>
		public int Quantity { get; private set; }

		/// <summary>
		/// Steam's flags on this item.
		/// </summary>
		public ItemFlags Flags { get; private set; }

		public ItemDefinition Definition => FindDefinition( DefinitionId );

		internal Item( InventoryItem item )
		{
			ItemId = item.ItemId;
			DefinitionId = item.DefinitionId;
			Acquired = item.Acquired;
			Quantity = item.Quantity;
			Flags = item.Flags;
		}
	}

	/// <summary>
	/// Waits for Steam to finish <paramref name="result"/>, up to <paramref name="timeout"/> if one's given, then reads
	/// its items. Null if it didn't finish or failed.
	/// </summary>
	internal static async Task<InventoryItem[]> ReadItemsAsync( SteamNative.InventoryResult result, TimeSpan? timeout = null, CancellationToken token = default )
	{
		var deadline = timeout is { } wait ? DateTime.UtcNow + wait : DateTime.MaxValue;
		while ( result.IsPending() && DateTime.UtcNow < deadline )
		{
			await Task.Delay( 10, token );
		}

		return result.IsOk() ? ParseItems( result.GetItemsJson() ) : null;
	}

	/// <summary>
	/// The items in <c>GetItemsJson</c>'s output. Empty for no json.
	/// </summary>
	internal static InventoryItem[] ParseItems( string json )
	{
		return string.IsNullOrEmpty( json ) ? Array.Empty<InventoryItem>() : Json.Deserialize<InventoryItem[]>( json ) ?? Array.Empty<InventoryItem>();
	}
}
