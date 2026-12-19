using Sandbox;

namespace RenderTests;

/// <summary>
/// A native attribute set keeping a managed copy (a scene object's) merges into a managed set, as a
/// custom object's <c>Attributes.MergeTo( Graphics.Attributes )</c> does on a backend that lowers attributes itself.
/// </summary>
[TestClass]
public class RenderAttributeShadowTest
{
	[TestMethod]
	public void NativeSetWithManagedCopyMergesIntoManagedSet()
	{
		var source = new RenderAttributes();
		source.KeepManagedCopy();
		source.Set( "Height", 2.5f );
		source.Set( "Offset", new Vector2( 3, 4 ) );
		source.SetCombo( "D_GRID", 1 );

		// Still a native set: it reads back natively
		Assert.IsFalse( source.IsManaged );
		Assert.AreEqual( 2.5f, source.GetFloat( "Height" ) );

		var target = RenderAttributes.CreateManaged();
		source.MergeTo( target );
		CollectionAssert.AreEqual( new[] { 2.5f }, target.Managed.GetFloats( "Height" ) );
		CollectionAssert.AreEqual( new[] { 3f, 4f }, target.Managed.GetFloats( "Offset" ) );
		Assert.AreEqual( 1, target.Managed.GetCombo( "D_GRID" ) );

		// The copy says when it changed, so what reads it converts it again only then
		var version = source.Shadow.Version;
		source.Set( "Height", 3.0f );
		Assert.AreNotEqual( version, source.Shadow.Version );
		CollectionAssert.AreEqual( new[] { 3f }, source.Shadow.GetFloats( "Height" ) );

		// Without the copy (a native set wrapped as it is) a native set has nothing to give a managed one
		var native = NativeEngine.CRenderAttributes.Create();
		var plain = NativeRenderAttributeBacking.Wrap( native );
		plain.Set( "Height", 2.5f );
		var empty = RenderAttributes.CreateManaged();
		plain.MergeTo( empty );
		Assert.IsNull( empty.Managed.GetFloats( "Height" ) );
		native.DeleteThis();
	}

	/// <summary>
	/// A native set merged into another native set that keeps a managed copy fills the copy too: the scene's render
	/// attributes merged into a camera's (Rust Legacy's time of day), which Borealis.Vulkan reads from the camera's copy.
	/// </summary>
	[TestMethod]
	public void MergeIntoNativeSetFillsItsManagedCopy()
	{
		var scene = new RenderAttributes();
		scene.KeepManagedCopy();
		scene.Set( "TodLayers", new Vector4( 0, 1, 0, 0.035f ) );
		scene.SetCombo( "D_ZONE_PLAIN", 1 );

		var camera = new RenderAttributes();
		camera.KeepManagedCopy();
		scene.MergeTo( camera );

		Assert.AreEqual( new Vector4( 0, 1, 0, 0.035f ), camera.GetVector4( "TodLayers" ), "the native merge still happens" );
		CollectionAssert.AreEqual( new[] { 0f, 1f, 0f, 0.035f }, camera.Shadow.GetFloats( "TodLayers" ) );
		Assert.AreEqual( 1, camera.Shadow.GetCombo( "D_ZONE_PLAIN" ) );
	}

	/// <summary>
	/// The render thread reads a camera's bool attributes (its early UI flag, planning the output) as the frame was handed
	/// over, from the managed copy, while the main thread writes the next frame's into the native set. Before, GetBool read
	/// the native set the main thread was writing, so it returned the next frame's value. Covers bools set as bools and as
	/// ints (native GetBool reads the int list, so a non-zero int is true) and missing keys returning the default.
	/// </summary>
	[TestMethod, DoNotParallelize]
	public void RenderThreadReadsTheSetAsHandedOverNotTheNativeSet()
	{
		var overlapping = Sandbox.Rendering.RenderSync.Overlapping;
		try
		{
			var camera = new RenderAttributes();
			Assert.IsFalse( camera.IsManaged, "a native set, with a managed copy" );
			camera.Set( "enableEarlyUI", true );
			camera.Set( "asInt", 2 );
			camera.Set( "offNow", false );

			// Handed over, then the main thread writes the next frame's values
			Sandbox.Rendering.RenderSync.Overlapping = true;
			Sandbox.Rendering.RenderSync.HandOver();
			camera.Set( "enableEarlyUI", false );
			camera.Set( "asInt", 0 );
			camera.Set( "offNow", true );

			bool early = false, asInt = false, offNow = true, missingTrue = false, missingFalse = true;
			var renderThread = new System.Threading.Thread( () =>
			{
				ThreadSafe.MarkRenderThread();
				early = camera.GetBool( "enableEarlyUI" );
				asInt = camera.GetBool( "asInt" );
				offNow = camera.GetBool( "offNow", true );
				missingTrue = camera.GetBool( "neverSet", true );
				missingFalse = camera.GetBool( "neverSet" );
			} );
			renderThread.Start();
			Assert.IsTrue( renderThread.Join( 10000 ) );

			Assert.IsTrue( early, "the frame handed over reads its own value" );
			Assert.IsTrue( asInt, "a non-zero int reads as true" );
			Assert.IsFalse( offNow, "a false value isn't replaced by the default" );
			Assert.IsTrue( missingTrue, "a missing key reads the default" );
			Assert.IsFalse( missingFalse, "a missing key reads the default" );

			Assert.IsFalse( camera.GetBool( "enableEarlyUI" ), "the main thread reads what it wrote" );
			Assert.IsFalse( camera.GetBool( "asInt", true ) );
			Assert.IsTrue( camera.GetBool( "offNow" ) );
			Assert.IsTrue( camera.GetBool( "neverSet", true ) );
		}
		finally
		{
			Sandbox.Rendering.RenderSync.Overlapping = overlapping;
		}
	}

	enum Quality { Low, High }

	[TestMethod, DoNotParallelize]
	public void RenderThreadReadsValuesTexturesAndCombosFromTheSameFrame()
	{
		var camera = new RenderAttributes();
		Assert.IsFalse( camera.IsManaged );

		void Write( int frame, Texture texture )
		{
			camera.Set( "Height", frame + 0.5f );
			camera.Set( "Offset", new Vector3( frame, 2, 3 ) );
			camera.Set( "Tint", new Vector4( 4, frame, 6, 7 ) );
			camera.Set( "View", new Angles( 8, 9, frame ) );
			camera.Set( "Transform", Matrix.CreateTranslation( new Vector3( frame, 2, 3 ) ) );
			camera.Set( "Index", int.MinValue + frame );
			camera.Set( "Mask", uint.MaxValue - (uint)frame );
			camera.Set( "Color", texture );
			camera.SetCombo( "D_ENABLED", frame == 1 );
			camera.SetCombo( "D_MODE", 256 + frame );
			camera.SetComboEnum( "D_QUALITY", frame == 1 ? Quality.High : Quality.Low );
		}

		object Read() => new
		{
			Height = camera.GetFloat( "Height" ),
			Offset = camera.GetVector( "Offset" ),
			Tint = camera.GetVector4( "Tint" ),
			View = camera.GetAngles( "View" ),
			Transform = camera.GetMatrix( "Transform" ),
			Index = camera.GetInt( "Index" ),
			Mask = camera.GetUInt( "Mask" ),
			Color = camera.GetTexture( "Color" ),
			Enabled = camera.GetComboBool( "D_ENABLED" ),
			Mode = camera.GetComboInt( "D_MODE" ),
			QualityLevel = camera.GetComboEnum( "D_QUALITY", Quality.Low ),
			Late = camera.GetFloat( "Late", -1f )
		};

		var overlapping = Sandbox.Rendering.RenderSync.Overlapping;
		try
		{
			Write( 1, Texture.White );
			var first = Read();
			Sandbox.Rendering.RenderSync.Overlapping = true;
			Sandbox.Rendering.RenderSync.HandOver();
			Write( 2, Texture.Black );
			camera.Set( "Late", 42f );
			var second = Read();

			object rendered = null;
			var renderThread = new System.Threading.Thread( () =>
			{
				ThreadSafe.MarkRenderThread();
				rendered = Read();
			} );
			renderThread.Start();
			Assert.IsTrue( renderThread.Join( 10000 ) );

			Assert.AreNotEqual( first, second );
			Assert.AreEqual( first, rendered, "all getters must see the handed-over frame" );
			Assert.AreEqual( second, Read(), "the main thread still sees its changes" );
		}
		finally
		{
			Sandbox.Rendering.RenderSync.Overlapping = overlapping;
		}
	}

	/// <summary>
	/// The managed copy as a set of its own (what a dynamic object draws with on Borealis.Vulkan) is managed, reads what's set
	/// on the native set after it's made, and is the same set every time.
	/// </summary>
	[TestMethod]
	public void ShadowSetIsTheManagedCopy()
	{
		var native = NativeEngine.CRenderAttributes.Create();
		var source = NativeRenderAttributeBacking.Wrap( native );
		Assert.IsNull( source.ShadowSet, "no copy, no set" );

		source.KeepManagedCopy();
		var set = source.ShadowSet;
		Assert.IsTrue( set.IsManaged );
		source.Set( "LineThickness", 3.0f );
		source.SetCombo( "D_NO_ZTEST", 1 );
		CollectionAssert.AreEqual( new[] { 3f }, set.Managed.GetFloats( "LineThickness" ) );
		Assert.AreEqual( 1, set.Managed.GetCombo( "D_NO_ZTEST" ) );
		Assert.AreSame( set, source.ShadowSet );
		native.DeleteThis();
	}

	/// <summary>
	/// Equal values compare equal as native's <c>CRenderAttributes::AreEqual</c> compares two sets, whatever order they were
	/// set in; a value, combo or object apart doesn't. Objects whose sets hold the same values share one when they draw.
	/// </summary>
	[TestMethod]
	public void SameValuesComparesWhatIsSet()
	{
		static RenderAttributes Make( float height, int combo, string name )
		{
			var set = RenderAttributes.CreateManaged();
			set.SetCombo( "D_GRID", combo );
			set.Set( "Height", height );
			set.Set( "Offset", new Vector2( 3, 4 ) );
			set.Managed.SetObject( "Name", name );
			return set;
		}

		var a = Make( 2.5f, 1, "white" );
		Assert.IsFalse( a.Managed.IsEmpty );
		Assert.IsTrue( RenderAttributes.CreateManaged().Managed.IsEmpty );

		var b = RenderAttributes.CreateManaged();
		b.Managed.SetObject( "Name", "white" );
		b.Set( "Offset", new Vector2( 3, 4 ) );
		b.Set( "Height", 2.5f );
		b.SetCombo( "D_GRID", 1 );
		Assert.IsTrue( a.Managed.SameValues( b.Managed ) );
		Assert.IsTrue( b.Managed.SameValues( a.Managed ) );

		Assert.IsFalse( a.Managed.SameValues( Make( 2.6f, 1, "white" ).Managed ) );
		Assert.IsFalse( a.Managed.SameValues( Make( 2.5f, 0, "white" ).Managed ) );
		Assert.IsFalse( a.Managed.SameValues( Make( 2.5f, 1, "black" ).Managed ) );

		b.Set( "Extra", 1.0f );
		Assert.IsFalse( a.Managed.SameValues( b.Managed ), "one more value" );
		b.Clear();
		Assert.IsTrue( b.Managed.IsEmpty );
	}

	/// <summary>
	/// A managed set filled every frame (a block's, a command list's) reuses its arrays: setting numbers, vectors, matrices,
	/// and constant bytes again, or after a clear, allocates nothing.
	/// </summary>
	[TestMethod, TestCategory( Allocations.Category )]
	public void SettingAgainAllocatesNothing()
	{
		var set = RenderAttributes.CreateManaged();
		void Fill( float f )
		{
			set.Set( "Height", f );
			set.Set( "Offset", new Vector4( f, 2, 3, 4 ) );
			set.Set( "World", Matrix.CreateTranslation( new Vector3( f, 0, 0 ) ) );
			set.SetData( "Block", new Vector4( f, 0, 0, 0 ) );
			set.SetCombo( "D_GRID", 1 );
		}

		Allocations.AssertSettles( "Setting values again", () =>
		{
			for ( int i = 0; i < 10; i++ )
			{
				Fill( i );
				if ( i == 5 ) set.Clear();
			}
		} );

		CollectionAssert.AreEqual( new[] { 9f, 2, 3, 4 }, set.Managed.GetFloats( "Offset" ) );
	}

	/// <summary>
	/// Merged values are the target's own: setting the source again, which writes its arrays in place, doesn't change what
	/// the target holds; and a reader can ask for just what was set after a version.
	/// </summary>
	[TestMethod]
	public void MergedValuesAreCopies()
	{
		var source = RenderAttributes.CreateManaged();
		source.Set( "Height", 2.5f );
		source.SetData( "Block", new Vector4( 1, 2, 3, 4 ) );
		var target = RenderAttributes.CreateManaged();
		source.MergeTo( target );

		source.Set( "Height", 7.0f );
		source.SetData( "Block", new Vector4( 5, 6, 7, 8 ) );
		CollectionAssert.AreEqual( new[] { 2.5f }, target.Managed.GetFloats( "Height" ) );
		CollectionAssert.AreEqual( new[] { 1f, 2, 3, 4 }, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>( (byte[])target.Managed.Get( "Block" ) ).ToArray() );

		// The same value again changes nothing: readers keep what they made at the version
		var version = target.Managed.Version;
		target.Set( "Height", 2.5f );
		Assert.AreEqual( version, target.Managed.Version, "setting the value it holds changes nothing" );

		target.Set( "Height", 3.5f );
		target.SetCombo( "D_GRID", 1 );
		var changed = new System.Collections.Generic.List<uint>();
		foreach ( var (token, _) in target.Managed.ValuesSince( version ) ) changed.Add( token );
		foreach ( var (token, _) in target.Managed.CombosSince( version ) ) changed.Add( token );
		CollectionAssert.AreEquivalent( new[] { new StringToken( "Height" ).Value, new StringToken( "D_GRID" ).Value }, changed );
	}
}
