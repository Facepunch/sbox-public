public sealed partial class Player
{
	/// <summary>
	/// The player's undo stack, if the player has an owner and the scene has an undo system.
	/// </summary>
	internal UndoSystem.PlayerStack Undo => Network.Owner is { } owner ? UndoSystem.Current?.For( owner.SteamId ) : null;
}
