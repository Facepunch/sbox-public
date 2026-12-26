using Sandbox.Engine;
using Sandbox.Platform;
using System.Collections.Generic;
using System.Reflection;

namespace SystemTests;

[TestClass]
[DoNotParallelize]
public class ChatShowUITests
{
	private GlobalContext _previousCurrent;
	private GlobalContext _previousGame;
	private bool _previousProjectShowUI;

	[TestInitialize]
	public void Initialize()
	{
		_previousCurrent = GlobalContext.Current;
		_previousGame = GlobalContext.Game;
		_previousProjectShowUI = ProjectSettings.Platform.ChatShowUI;

		GlobalContext.Current = GlobalContext.Game = new GlobalContext { TypeLibrary = SharedTypeLibrary.ScriptingWithSystem };
	}

	[TestCleanup]
	public void Cleanup()
	{
		ProjectSettings.Platform.ChatShowUI = _previousProjectShowUI;
		GlobalContext.Game.Shutdown();
		GlobalContext.Current = _previousCurrent;
		GlobalContext.Game = _previousGame;
	}

	[TestMethod]
	public void DefaultsToProjectSettings()
	{
		ProjectSettings.Platform.ChatShowUI = true;
		Assert.IsTrue( Chat.ShowUI );

		ProjectSettings.Platform.ChatShowUI = false;
		Assert.IsFalse( Chat.ShowUI );
	}

	[TestMethod]
	public void RuntimeOverrideDoesNotMutateProjectSettings()
	{
		ProjectSettings.Platform.ChatShowUI = true;

		Chat.ShowUI = false;
		Assert.IsFalse( Chat.ShowUI );
		Assert.IsTrue( ProjectSettings.Platform.ChatShowUI );

		ProjectSettings.Platform.ChatShowUI = false;
		Chat.ShowUI = true;
		Assert.IsTrue( Chat.ShowUI );
		Assert.IsFalse( ProjectSettings.Platform.ChatShowUI );
	}

	[TestMethod]
	public void MenuScopeReadsGameScopeOverride()
	{
		ProjectSettings.Platform.ChatShowUI = true;

		using ( GlobalContext.GameScope() )
		{
			Chat.ShowUI = false;
		}

		using ( GlobalContext.MenuScope() )
		{
			Assert.IsFalse( Chat.ShowUI );
		}

		using ( GlobalContext.GameScope() )
		{
			Chat.ShowUI = true;
		}

		using ( GlobalContext.MenuScope() )
		{
			Assert.IsTrue( Chat.ShowUI );
		}
	}

	[TestMethod]
	public void SessionResetsClearOverride()
	{
		ProjectSettings.Platform.ChatShowUI = true;

		Chat.ShowUI = false;
		Assert.IsFalse( Chat.ShowUI );
		Chat.Reset();
		Assert.IsTrue( Chat.ShowUI );

		Chat.ShowUI = false;
		Assert.IsFalse( Chat.ShowUI );
		GlobalContext.Game.Reset();
		Assert.IsTrue( Chat.ShowUI );

		Chat.ShowUI = false;
		Assert.IsFalse( Chat.ShowUI );
		Game.Shutdown();
		Assert.IsTrue( Chat.ShowUI );

		Chat.ShowUI = false;
		Assert.IsFalse( Chat.ShowUI );
		GlobalContext.Game.Shutdown();
		Assert.IsTrue( Chat.ShowUI );
	}

	[TestMethod]
	public void ScriptsCanReadAndWriteShowUI()
	{
		ProjectSettings.Platform.ChatShowUI = true;

		var resolver = new TypeLibraryScriptResolver( Game.TypeLibrary );
		var members = new List<MemberInfo>();
		resolver.GetMembers( typeof( Chat ), members );
		Assert.IsTrue( members.OfType<PropertyInfo>().Any( p => p.Name == nameof( Chat.ShowUI ) && p.GetMethod.IsPublic && p.SetMethod.IsPublic ) );
		Assert.IsFalse( members.Any( m => m.Name == nameof( Chat.Reset ) ) );

		var hide = Game.Scripting.CreateScript( "Sandbox.Platform.Chat.ShowUI = false; return Sandbox.Platform.Chat.ShowUI;" );
		Assert.IsFalse( hide.RunAndReturn<bool>(), hide.LastError?.ToString() );
		Assert.IsNull( hide.LastError );
		Assert.IsFalse( Chat.ShowUI );
		Assert.IsTrue( ProjectSettings.Platform.ChatShowUI );

		var show = Game.Scripting.CreateScript( "Sandbox.Platform.Chat.ShowUI = true; return Sandbox.Platform.Chat.ShowUI;" );
		Assert.IsTrue( show.RunAndReturn<bool>(), show.LastError?.ToString() );
		Assert.IsNull( show.LastError );
		Assert.IsTrue( Chat.ShowUI );
	}
}
