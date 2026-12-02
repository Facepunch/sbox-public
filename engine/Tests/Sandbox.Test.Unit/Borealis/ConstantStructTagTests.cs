using Borealis.Backend;

namespace BorealisTests;

/// <summary>
/// Development builds remember which struct a constant buffer's bytes were written from (<c>SetData&lt;T&gt;</c>), so the
/// renderer can check its fields against the shader's members (<see cref="BindingChecks"/>). The tag goes with the bytes:
/// a merge into another set keeps it, and untyped bytes written over them (the same length, into the same array) clear
/// it. It used to ride on whichever array held the bytes: lost on a copy, kept over raw bytes.
/// </summary>
[TestClass]
public class ConstantStructTagTests
{
#pragma warning disable CS0649 // laid out, never set
	struct Settings
	{
		public System.Numerics.Vector4 Tint;
		public float Strength, Pad0, Pad1, Pad2;
	}
#pragma warning restore CS0649

	[TestMethod]
	public void StructTagsFollowTheirBytes()
	{
		var checks = ShaderDrawer.CheckBindingsByDefault;
		ShaderDrawer.CheckBindingsByDefault = true;
		try
		{
			var name = new StringToken( "SettingsForTagTest" );
			var bytes = new byte[System.Runtime.CompilerServices.Unsafe.SizeOf<Settings>()];

			var set = new ManagedRenderAttributes();
			set.SetBytes( name, bytes, typeof( Settings ) );
			Assert.AreEqual( typeof( Settings ), BindingChecks.DescriptionOf( (byte[])set.Get( name ) ), "written typed" );

			var merged = new ManagedRenderAttributes();
			set.MergeTo( merged );
			Assert.AreNotSame( set.Get( name ), merged.Get( name ), "copied bytes" );
			Assert.AreEqual( typeof( Settings ), BindingChecks.DescriptionOf( (byte[])merged.Get( name ) ), "a merge keeps the struct" );

			var raw = new byte[bytes.Length];
			raw[0] = 1;
			set.SetBytes( name, raw );
			Assert.IsNull( BindingChecks.DescriptionOf( (byte[])set.Get( name ) ), "untyped bytes over them clear it" );
		}
		finally
		{
			ShaderDrawer.CheckBindingsByDefault = checks;
		}
	}
}
