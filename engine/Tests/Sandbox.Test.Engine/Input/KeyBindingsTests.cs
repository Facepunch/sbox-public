using NativeEngine;
using Sandbox.Engine;
using System;
using System.Text.Json.Nodes;

namespace EngineTests;

[TestClass, DoNotParallelize]
public class KeyBindingsTests
{
	[TestInitialize] public void Initialize() => KeyBindings.Reset();
	[TestCleanup] public void Cleanup() => KeyBindings.Reset();

	[TestMethod]
	public void UserOverridesAndExplicitUnbindsSurviveSaving()
	{
		KeyBindings.LoadDefaults( """{"bindings":{"w":"+forward","a":"+left"}}""" );
		KeyBindings.Read( """{"bindings":{"W":"<unbound>","future_key":"keep_me"},"version":"preserve"}""" );
		Assert.AreEqual( "", KeyBindings.GetBinding( ButtonCode.KEY_W ) );
		Assert.AreEqual( "+left", KeyBindings.GetBinding( ButtonCode.KEY_A ) );
		KeyBindings.Bind( "b", "say", "hello world" );
		KeyBindings.Unbind( "c" );
		var json = KeyBindings.Write();
		var user = JsonNode.Parse( json, new JsonNodeOptions { PropertyNameCaseInsensitive = true } );
		var saved = user["bindings"];
		Assert.AreEqual( "", saved["w"].GetValue<string>() );
		Assert.AreEqual( "say hello world", saved["b"].GetValue<string>() );
		Assert.IsNull( saved["a"] );
		Assert.IsNull( saved["c"] );
		Assert.AreEqual( "keep_me", saved["future_key"].GetValue<string>() );
		Assert.AreEqual( "preserve", user["version"].GetValue<string>() );
		KeyBindings.Read( json );
		Assert.AreEqual( "", KeyBindings.GetBinding( ButtonCode.KEY_W ) );
		Assert.AreEqual( "say hello world", KeyBindings.GetBinding( ButtonCode.KEY_B ) );
	}

	[TestMethod]
	public void DefaultResetDiscardsOldOverridesAndConfig()
	{
		KeyBindings.LoadDefaults( """{"bindings":{"w":"+forward"}}""" );
		KeyBindings.Read( """{"bindings":{"w":"+jump"},"old":"data"}""" );
		KeyBindings.ResetToDefaults();
		Assert.AreEqual( "+forward", KeyBindings.GetBinding( ButtonCode.KEY_W ) );
		var saved = JsonNode.Parse( KeyBindings.Write() );
		Assert.IsNull( saved["old"] );
		Assert.AreEqual( 0, saved["bindings"].AsObject().Count );
	}

	[TestMethod]
	public void DefaultsMergeAndUnbindAllOverridesThem()
	{
		KeyBindings.LoadDefaults( """{"bindings":{"w":"+forward","a":"+left"}}""" );
		KeyBindings.LoadDefaults( """{"bindings":{"W":"+jump"}}""" );
		KeyBindings.Read( "{}" );
		Assert.AreEqual( "+jump", KeyBindings.GetBinding( ButtonCode.KEY_W ) );
		Assert.AreEqual( "+left", KeyBindings.GetBinding( ButtonCode.KEY_A ) );
		KeyBindings.UnbindAll();
		KeyBindings.Read( KeyBindings.Write() );
		Assert.AreEqual( "", KeyBindings.GetBinding( ButtonCode.KEY_W ) );
		Assert.AreEqual( "", KeyBindings.GetBinding( ButtonCode.KEY_A ) );
	}

	[TestMethod]
	public void LegacyBindingsMigrateToJson()
	{
		KeyBindings.LoadDefaults( """{"bindings":{"w":"+forward","a":"+left"}}""" );
		var migrated = KeyBindings.ReadLegacy( """
			"config" { "bindings" { "w" "<unbound>" "b" "say hello" "future_key" "keep_me" } "version" "preserve" }
			""" );
		Assert.IsTrue( migrated );
		var saved = KeyBindings.Write();
		var document = JsonNode.Parse( saved );
		Assert.AreEqual( "", document["bindings"]["w"].GetValue<string>() );
		Assert.AreEqual( "keep_me", document["bindings"]["future_key"].GetValue<string>() );
		Assert.AreEqual( "preserve", document["version"].GetValue<string>() );
		Assert.IsTrue( KeyBindings.Read( saved ) );
		Assert.AreEqual( "", KeyBindings.GetBinding( ButtonCode.KEY_W ) );
		Assert.AreEqual( "+left", KeyBindings.GetBinding( ButtonCode.KEY_A ) );
		Assert.AreEqual( "say hello", KeyBindings.GetBinding( ButtonCode.KEY_B ) );
	}

	/// <summary>
	/// Native startup aborts when loading the defaults throws, and KeyValues allows a key to be repeated.
	/// </summary>
	[TestMethod]
	[DataRow( "F1" )]
	[DataRow( "f1" )]
	public void RepeatedKeyInDefaultsFileUsesTheLastBinding( string repeated )
	{
		var text = "\"config\" { \"bindings\" { \"F1\" \"first\" \"F2\" \"other\" \"" + repeated + "\" \"last\" } }";
		var loaded = false;
		Exception error = null;
		try
		{
			loaded = KeyBindings.LoadLegacyDefaults( text );
		}
		catch ( Exception e )
		{
			error = e;
		}

		Assert.IsNull( error, $"Loading the defaults threw: {error?.Message}" );
		Assert.IsTrue( loaded );
		KeyBindings.ResetToDefaults();
		Assert.AreEqual( "last", KeyBindings.GetBinding( ButtonCode.KEY_F1 ) );
		Assert.AreEqual( "other", KeyBindings.GetBinding( ButtonCode.KEY_F2 ) );
	}

	/// <summary>
	/// Defaults that aren't strings bind their JSON text, so booleans stay lowercase.
	/// </summary>
	[TestMethod]
	public void BooleanAndNumberDefaultsBindTheirJsonText()
	{
		KeyBindings.LoadDefaults( """{"bindings":{"F1":true,"F2":false,"F3":5}}""" );
		KeyBindings.ResetToDefaults();
		Assert.AreEqual( "true", KeyBindings.GetBinding( ButtonCode.KEY_F1 ) );
		Assert.AreEqual( "false", KeyBindings.GetBinding( ButtonCode.KEY_F2 ) );
		Assert.AreEqual( "5", KeyBindings.GetBinding( ButtonCode.KEY_F3 ) );
	}

	[TestMethod]
	public void InvalidJsonDoesNotReplaceBindings()
	{
		KeyBindings.Bind( "a", "first" );
		Assert.IsFalse( KeyBindings.Read( "{broken" ) );
		Assert.IsFalse( KeyBindings.Read( "null" ) );
		Assert.AreEqual( "first", KeyBindings.GetBinding( ButtonCode.KEY_A ) );
	}

	[TestMethod]
	public void InvalidKeysCannotChangeBindings()
	{
		KeyBindings.Bind( "a", "first" );
		KeyBindings.Bind( "not_a_key", "second" );
		KeyBindings.Unbind( "aux-1" );
		KeyBindings.SetBinding( (ButtonCode)int.MaxValue, "invalid" );
		Assert.AreEqual( "first", KeyBindings.GetBinding( ButtonCode.KEY_A ) );
		Assert.IsNull( KeyBindings.GetBinding( ButtonCode.BUTTON_CODE_INVALID ) );
	}
}

[TestClass, DoNotParallelize]
public class MouseLookTests
{
	/// <summary>
	/// The same mouse movement turns the view by the same amount whatever size the game window is.
	/// https://github.com/Facepunch/sbox-public/issues/1647
	/// </summary>
	[TestMethod]
	public void MouseLookIgnoresWindowSize()
	{
		var screenSize = Screen.Size;
		var sensitivity = Preferences.Sensitivity;
		var invertPitch = Preferences.InvertMousePitch;
		var invertYaw = Preferences.InvertMouseYaw;
		var suppressed = Sandbox.Input.Suppressed;
		var swipe = new Vector2( 96, -48 );
		var frame = Sandbox.Input.Context.Create( "Test.Look" );
		using var context = frame.Push();
		try
		{
			Preferences.Sensitivity = 8;
			Preferences.InvertMousePitch = Preferences.InvertMouseYaw = false;
			Sandbox.Input.Suppressed = false;

			foreach ( var size in new Vector2[] { new( 1920, 1080 ), new( 640, 360 ), new( 3840, 2160 ), new( 500, 1400 ) } )
			{
				Screen.Size = size;
				Sandbox.Input.AddMouseMovement( swipe );
				frame.Flip();

				// Other contexts accumulate the movement too, so take it back out of them
				Sandbox.Input.AddMouseMovement( -swipe );

				Angles look;
				using ( Sandbox.Input.PlayerScope( Sandbox.Input.PlayerIndex.KeyboardAndMouse ) )
				{
					look = Sandbox.Input.AnalogLook;
				}

				// Leave nothing accumulated for the next size
				frame.Flip();

				Assert.AreEqual( -4f, look.pitch, 0.001f, $"Pitch at {size}" );
				Assert.AreEqual( -8f, look.yaw, 0.001f, $"Yaw at {size}" );
			}
		}
		finally
		{
			Screen.Size = screenSize;
			Preferences.Sensitivity = sensitivity;
			Preferences.InvertMousePitch = invertPitch;
			Preferences.InvertMouseYaw = invertYaw;
			Sandbox.Input.Suppressed = suppressed;
		}
	}
}
