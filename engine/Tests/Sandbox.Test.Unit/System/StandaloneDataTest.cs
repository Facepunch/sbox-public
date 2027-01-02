using System;
using System.IO;
using Sandbox;

namespace SystemTests;

[TestClass]
public class StandaloneDataTest
{
	[TestMethod]
	public void TheGameIsReadBackFromTheEndOfItsExecutable()
	{
		var executable = Path.GetTempFileName();
		try
		{
			File.WriteAllBytes( executable, new byte[100] );
			Assert.ThrowsException<InvalidDataException>( () => StandaloneData.Read( executable ), "an executable without a game" );

			new StandaloneData( new StandaloneManifest { Name = "Été 🎮", Ident = "test.game" }, "{ \"Title\": \"Été\" }" ).AppendTo( executable );
			var read = StandaloneData.Read( executable );
			Assert.AreEqual( "Été 🎮", read.Manifest.Name );
			Assert.AreEqual( "test.game", read.Manifest.Ident );
			Assert.AreEqual( "{ \"Title\": \"Été\" }", read.ProjectConfig );

			File.WriteAllBytes( executable, File.ReadAllBytes( executable )[^20..] );
			Assert.ThrowsException<InvalidDataException>( () => StandaloneData.Read( executable ), "a game cut short" );
		}
		finally
		{
			File.Delete( executable );
		}
	}
}
