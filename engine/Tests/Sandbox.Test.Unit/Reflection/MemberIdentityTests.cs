using System;

namespace ReflectionTests;

[TestClass]
[DoNotParallelize]
public class MemberIdentityTests
{
	System.Reflection.Assembly ThisAssembly => GetType().Assembly;

	[TestMethod]
	public void JoinedHashMatchesHashOfJoinedString()
	{
		string[][] cases = [["", ""], [null, "Name"], ["Int32", null, "Method", ""], [new string( 'x', 600 ), "Name"]];
		foreach ( var parts in cases )
		{
			Assert.AreEqual( string.Join( ".", parts ).FastHash(), MemberDescription.FastHashJoined( parts ) );
		}
	}

	[TestMethod]
	public void MemberIdentitiesSurviveAssemblyReload()
	{
		var scriptIdentity = MethodDescription.GetScriptIdentity( typeof( MemberIdentityTarget ).GetMethod( nameof( MemberIdentityTarget.Combine ) ) );
		var tl = new Sandbox.Internal.TypeLibrary();
		tl.AddAssembly( ThisAssembly, true );

		try
		{
			var type = tl.GetType<MemberIdentityTarget>();

			var method = type.GetMethod( nameof( MemberIdentityTarget.Combine ) );
			Assert.AreEqual( "Int32.ReflectionTests.MemberIdentityTarget.Combine.String,Single".FastHash(), method.Identity );
			Assert.AreEqual( scriptIdentity, method.Identity );

			var noParameters = type.GetMethod( nameof( MemberIdentityTarget.Nothing ) );
			Assert.AreEqual( "Void.ReflectionTests.MemberIdentityTarget.Nothing.".FastHash(), noParameters.Identity );

			var property = type.GetProperty( nameof( MemberIdentityTarget.Value ) );
			Assert.AreEqual( "ReflectionTests.MemberIdentityTarget.Value".FastHash(), property.Identity );
			Assert.AreSame( property, tl.GetMemberByIdent( property.Identity ) );

			var ident = property.Ident;
			Assert.IsNotNull( ident );

			tl.RemoveAssembly( ThisAssembly );
			Assert.IsFalse( type.IsValid );

			tl.AddAssembly( ThisAssembly, true );

			Assert.AreSame( type, tl.GetType<MemberIdentityTarget>() );
			Assert.IsTrue( type.IsValid );
			Assert.AreSame( property, type.GetProperty( nameof( MemberIdentityTarget.Value ) ) );
			Assert.AreSame( method, type.GetMethod( nameof( MemberIdentityTarget.Combine ) ) );
			Assert.AreEqual( ident, property.Ident );
			Assert.IsNotNull( property.MemberInfo );
		}
		finally
		{
			tl.RemoveAssembly( ThisAssembly );
		}
	}
}

[Expose]
public class MemberIdentityTarget
{
	public int Value { get; set; }

	public int Combine( string text, float amount ) => text.Length + (int)amount;

	public void Nothing() { }
}
