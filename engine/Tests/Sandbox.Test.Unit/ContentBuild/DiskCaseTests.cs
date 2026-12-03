using System;
using System.IO;
using Sandbox.ContentBuild;

namespace ContentBuild;

/// <summary>
/// Outputs are named in lowercase and published beside sources whose folders keep their case: on a case-sensitive disk
/// they go into the source's folder, not a lowercase copy of it.
/// </summary>
[TestClass]
public class DiskCaseTests
{
	[TestMethod]
	public void OutputsGoInTheFoldersAsTheDiskSpellsThem()
	{
		var root = Directory.CreateTempSubdirectory( "diskcase" ).FullName + Path.DirectorySeparatorChar;
		try
		{
			Directory.CreateDirectory( Path.Combine( root, "models", "SmartTrousers", "Materials" ) );
			var asked = Path.Combine( root, "models", "smarttrousers", "materials", "smarttrousers.vmat_c" );

			var resolved = DiskCase.Respell( root, asked );

			var expected = OperatingSystem.IsLinux() ? Path.Combine( root, "models", "SmartTrousers", "Materials", "smarttrousers.vmat_c" ) : asked;
			Assert.AreEqual( expected, resolved );

			// Folders that don't exist yet are made as the key spells them
			var fresh = Path.Combine( root, "models", "smarttrousers", "new", "x.vtex_c" );
			Assert.AreEqual( OperatingSystem.IsLinux() ? Path.Combine( root, "models", "SmartTrousers", "new", "x.vtex_c" ) : fresh, DiskCase.Respell( root, fresh ) );
		}
		finally
		{
			Directory.Delete( root, true );
		}
	}
}
