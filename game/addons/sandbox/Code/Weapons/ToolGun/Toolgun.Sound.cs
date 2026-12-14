public partial class Toolgun : ScreenWeapon
{
	/// <summary>
	/// Plays a tool mode sound at the muzzle, if there's one at <paramref name="path"/>.
	/// </summary>
	public void PlayModeSound( string path )
	{
		if ( ResourceLibrary.Get<SoundEvent>( path ) is not { } sound ) return;

		Sound.Play( sound, GetMuzzleTransform().Position );
	}

	/// <summary>
	/// Plays toolgun.mode.{mode}.stage{stage}.sound, the mode being the tool's class name without "Tool" (rope for RopeTool).
	/// </summary>
	public void PlayStageSound( ToolMode mode, int stage )
	{
		var name = mode.GetType().Name;
		if ( name.EndsWith( "Tool", StringComparison.Ordinal ) )
			name = name[..^4];

		PlayModeSound( $"weapons/toolgun/sounds/toolgun.mode.{name.ToLowerInvariant()}.stage{stage}.sound" );
	}
}
