using System.Globalization;

namespace EngineTests;

[TestClass]
public class AmbientCultureTest
{
	// A writable culture can be changed in place by anything that reads it, for the whole process
	[TestMethod]
	public void EngineCultureIsReadOnly()
	{
		Assert.IsTrue( CultureInfo.CurrentCulture.IsReadOnly, "The engine's culture can be changed in place" );
		Assert.IsTrue( CultureInfo.CurrentUICulture.IsReadOnly, "The engine's UI culture can be changed in place" );
		Assert.IsTrue( CultureInfo.DefaultThreadCurrentCulture is null or { IsReadOnly: true } );
		Assert.IsTrue( CultureInfo.DefaultThreadCurrentUICulture is null or { IsReadOnly: true } );
	}
}
