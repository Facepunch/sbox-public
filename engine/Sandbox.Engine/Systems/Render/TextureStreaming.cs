namespace Sandbox.Rendering;

/// <summary>
/// Gives global access to the texture streaming system.
/// </summary>
public static class TextureStreaming
{
	/// <summary>
	/// Run a block of code with texture streaming disabled: the textures it loads have every mip from the start, so what it
	/// renders right away isn't blurry. Ones loaded before it keep the mips they have.
	/// </summary>
	public static void ExecuteWithDisabled( Action action )
	{
		using ( Disable() ) action();
	}

	static readonly System.Threading.Lock sync = new();
	static int disabled;

	/// <summary>
	/// <see cref="ExecuteWithDisabled"/> until disposed. Held across awaits these can overlap and end in any order, so
	/// they're counted.
	/// </summary>
	internal static IDisposable Disable()
	{
		Count( 1 );
		var held = true;
		return new Sandbox.Utility.DisposeAction( () =>
		{
			if ( !held ) return;
			held = false;
			Count( -1 );
		} );
	}

	static void Count( int change )
	{
		lock ( sync )
		{
			disabled += change;
			if ( Borealis.RenderHost.Current?.Device is Borealis.Backend.BackendDevice device ) device.LoadTexturesWhole = disabled > 0;
		}
	}
}
