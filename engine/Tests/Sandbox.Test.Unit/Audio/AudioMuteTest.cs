using Sandbox.Audio;
using System.Reflection;

namespace AudioTests;

[TestClass]
[DoNotParallelize]
public class AudioMuteTest
{
	bool _previousMute;
	bool _previousEditorMute;
	bool _previousMuteLoseFocus;

	[TestInitialize]
	public void Initialize()
	{
		_previousMute = AudioEngine.Mute;
		_previousEditorMute = AudioEngine.EditorMute;
		_previousMuteLoseFocus = AudioEngine.MuteLoseFocus;

		AudioEngine.Mute = false;
		AudioEngine.EditorMute = false;
		AudioEngine.MuteLoseFocus = false;
	}

	[TestCleanup]
	public void Cleanup()
	{
		AudioEngine.Mute = _previousMute;
		AudioEngine.EditorMute = _previousEditorMute;
		AudioEngine.MuteLoseFocus = _previousMuteLoseFocus;
	}

	[TestMethod]
	public void EditorMuteAppliesOnlyInEditor()
	{
		AudioEngine.EditorMute = true;

		Assert.IsTrue( AudioEngine.ShouldMute( isEditor: true, isAppActive: true ) );
		Assert.IsFalse( AudioEngine.ShouldMute( isEditor: false, isAppActive: true ) );
	}

	[TestMethod]
	public void GlobalMuteAppliesInClientAndEditor()
	{
		AudioEngine.Mute = true;

		Assert.IsTrue( AudioEngine.ShouldMute( isEditor: false, isAppActive: true ) );
		Assert.IsTrue( AudioEngine.ShouldMute( isEditor: true, isAppActive: true ) );
	}

	[TestMethod]
	public void LoseFocusMuteAppliesWhenUnfocused()
	{
		AudioEngine.MuteLoseFocus = true;

		Assert.IsFalse( AudioEngine.ShouldMute( isEditor: false, isAppActive: true ) );
		Assert.IsTrue( AudioEngine.ShouldMute( isEditor: false, isAppActive: false ) );
		Assert.IsFalse( AudioEngine.ShouldMute( isEditor: true, isAppActive: true ) );
		Assert.IsTrue( AudioEngine.ShouldMute( isEditor: true, isAppActive: false ) );
	}

	[TestMethod]
	public void EditorMuteConVarDoesNotMutateClientMute()
	{
		var muteProp = typeof( AudioEngine ).GetProperty( nameof( AudioEngine.Mute ), BindingFlags.Static | BindingFlags.Public );
		var editorMuteProp = typeof( AudioEngine ).GetProperty( nameof( AudioEngine.EditorMute ), BindingFlags.Static | BindingFlags.Public );
		var muteAttr = muteProp.GetCustomAttribute<ConVarAttribute>();
		var editorMuteAttr = editorMuteProp.GetCustomAttribute<ConVarAttribute>();

		Assert.IsNotNull( muteAttr );
		Assert.IsNotNull( editorMuteAttr );
		Assert.AreEqual( "snd_mute", muteAttr.Name );
		Assert.AreEqual( "snd_mute_editor", editorMuteAttr.Name );
		Assert.IsTrue( editorMuteAttr.Saved );
		Assert.IsTrue( editorMuteAttr.Flags.HasFlag( ConVarFlags.Protected ) );

		var hadMute = ConVarSystem.Members.TryGetValue( muteAttr.Name, out var previousMuteCmd );
		var hadEditorMute = ConVarSystem.Members.TryGetValue( editorMuteAttr.Name, out var previousEditorMuteCmd );

		ConVarSystem.Members[muteAttr.Name] = new ManagedCommand( typeof( AudioEngine ).Assembly, muteProp, muteAttr );
		ConVarSystem.Members[editorMuteAttr.Name] = new ManagedCommand( typeof( AudioEngine ).Assembly, editorMuteProp, editorMuteAttr );
		try
		{
			Editor.ConsoleSystem.SetValue( "snd_mute_editor", 1 );

			Assert.IsTrue( Editor.ConsoleSystem.GetValue( "snd_mute_editor" ).ToBool() );
			Assert.IsTrue( AudioEngine.EditorMute );
			Assert.IsFalse( AudioEngine.Mute );
			Assert.IsFalse( Editor.ConsoleSystem.GetValue( "snd_mute" ).ToBool() );
			Assert.IsTrue( AudioEngine.ShouldMute( isEditor: true, isAppActive: true ) );
			Assert.IsFalse( AudioEngine.ShouldMute( isEditor: false, isAppActive: true ) );

			// Game code cannot overwrite the protected editor mute convar.
			ConsoleSystem.SetValue( "snd_mute_editor", 0 );
			Assert.IsTrue( AudioEngine.EditorMute );

			Editor.ConsoleSystem.SetValue( "snd_mute_editor", 0 );
			Assert.IsFalse( AudioEngine.EditorMute );
			Assert.IsFalse( AudioEngine.ShouldMute( isEditor: true, isAppActive: true ) );
		}
		finally
		{
			if ( hadMute ) ConVarSystem.Members[muteAttr.Name] = previousMuteCmd;
			else ConVarSystem.Members.Remove( muteAttr.Name );

			if ( hadEditorMute ) ConVarSystem.Members[editorMuteAttr.Name] = previousEditorMuteCmd;
			else ConVarSystem.Members.Remove( editorMuteAttr.Name );
		}
	}
}
