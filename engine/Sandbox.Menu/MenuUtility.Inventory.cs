namespace Sandbox;

public static partial class MenuUtility
{
	public static class Inventory
	{
		public static Task<bool> CheckOut( List<Sandbox.Services.Inventory.ItemDefinition> cart )
		{
			return Sandbox.Services.Inventory.CheckOut( cart );
		}

		/// <summary>
		/// Open this item's Steam Community Market listing - in the Steam overlay, or the browser without one.
		/// False if it isn't marketable.
		/// </summary>
		public static bool OpenMarketPage( Sandbox.Services.Inventory.ItemDefinition definition )
		{
			if ( definition?.MarketUrl is not { } url ) return false;

			if ( !Sandbox.SteamApi.SteamFriends.OpenWebOverlay( url ) )
				OpenUrl( url );

			return true;
		}
	}
}
