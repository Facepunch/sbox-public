namespace EngineTests;

/// <summary>
/// Settings read from native convars every frame are kept until a convar changes, and native's own changes count: a convar
/// set inside native (a cfg exec, its console) moves <c>ConVarSystem.Changes</c> through its global change listener.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ConVarChangeTests
{
	[TestMethod]
	public void NativeChangesReachTheUpscalerAtOnce()
	{
		var upscaling = ConVarSystem.Find( "r_upscaling" );
		var renderScale = ConVarSystem.Find( "r_render_scale" );
		Assert.IsNotNull( upscaling, "r_upscaling" );
		Assert.IsNotNull( renderScale, "r_render_scale" );

		var (previousUpscaling, previousScale) = (upscaling.Value, renderScale.Value);
		try
		{
			ConVarSystem.SetValue( "r_upscaling", "0", true );
			ConVarSystem.SetValue( "r_render_scale", "1", true );
			Assert.AreEqual( 1.0f, BorealisVulkanUpscaler.Settings().Scale );

			// Set straight on the native convar, past ConVarSystem.SetValue: only native's listener sees it
			var before = ConVarSystem.Changes;
			renderScale.Value = "0.5";
			Assert.AreNotEqual( before, ConVarSystem.Changes, "native's change is counted" );

			var (mode, scale) = BorealisVulkanUpscaler.Settings();
			Assert.AreEqual( 0.5f, scale, "read again the next time" );
			Assert.AreEqual( BorealisVulkanUpscaler.Mode.Stretch, mode );
		}
		finally
		{
			ConVarSystem.SetValue( "r_upscaling", previousUpscaling, true );
			ConVarSystem.SetValue( "r_render_scale", previousScale, true );
		}
	}

	/// <summary>
	/// The standalone game and the editor save the engine's variables to the same cookies. A master volume of 0 set in the
	/// game's settings must not silence the editor, which has no setting to turn it back up, and the editor's own volume
	/// must not change the game's.
	/// </summary>
	[TestMethod]
	public void EditorKeepsItsOwnMasterVolume()
	{
		var volume = ConVarSystem.Find( "volume" ) as ManagedCommand;
		Assert.IsNotNull( volume, "volume" );

		var previous = Sound.MasterVolume;
		var files = new MemoryFileSystem();
		var cookies = new CookieContainer( "engine", true, files );
		void Register()
		{
			var command = new ManagedCommand( volume.assembly, volume.member, volume.attribute, cookies );
			ConVarSystem.Members.Remove( "volume" );
			ConVarSystem.AddConVar( command );
		}

		try
		{
			// Start audible whatever volume this host has, so muting is a change
			Sound.MasterVolume = 1.0f;

			// The standalone game mutes itself in its audio settings, which set the variable as MenuUtility.SetConsoleVariable does
			using ( Application.EditorScopeForTests( false ) )
			{
				Register();
				ConVarSystem.SetValue( "volume", "0", true );
			}

			Assert.IsTrue( cookies.TryGetString( "convar.volume", out var saved ), "the game saves its volume" );
			Assert.AreEqual( 0.0f, float.Parse( saved ) );

			using ( Application.EditorScopeForTests( true ) )
			{
				// The editor starts afterwards against the same saved values
				Sound.MasterVolume = 1.0f;
				Register();
				Assert.AreEqual( 1.0f, Sound.MasterVolume, "the editor isn't muted by the game's saved volume" );

				// The editor's own volume comes back the next time it starts
				ConVarSystem.SetValue( "volume", "0.5", true );
				Sound.MasterVolume = 1.0f;
				Register();
				Assert.AreEqual( 0.5f, Sound.MasterVolume, "the editor restores its own saved volume" );
			}

			Assert.IsTrue( cookies.TryGetString( "convar.volume", out saved ) );
			Assert.AreEqual( 0.0f, float.Parse( saved ), "the game keeps its own saved volume" );
		}
		finally
		{
			cookies.StopTimer();
			ConVarSystem.Members["volume"] = volume;
			Sound.MasterVolume = previous;
			files.Dispose();
		}
	}

	/// <summary>
	/// The same on a host that starts muted, as one does whose own saved volume is 0.
	/// </summary>
	[TestMethod]
	public void EditorKeepsItsOwnMasterVolumeOnMutedHost()
	{
		var previous = Sound.MasterVolume;
		try
		{
			Sound.MasterVolume = 0.0f;
			EditorKeepsItsOwnMasterVolume();
			Assert.AreEqual( 0.0f, Sound.MasterVolume, "the host's volume is put back" );
		}
		finally
		{
			Sound.MasterVolume = previous;
		}
	}
}
