namespace ReflectionTests;

[TestClass]
public class BaseDisplayTests
{
	[Category( "Group" ), Icon( "home" )]
	class Root;
	class Middle : Root;
	[Icon( "bolt" )]
	class First : Middle;
	class Second : Middle;

	[TestMethod]
	public void InheritedDisplayAttributesStayIndependentAcrossSiblings()
	{
		var library = new Sandbox.Internal.TypeLibrary();
		try
		{
			library.AddTypes( [typeof( Root ), typeof( Middle ), typeof( First ), typeof( Second )], true );
			foreach ( var type in new[] { typeof( First ), typeof( Second ) } )
			{
				var expected = DisplayInfo.ForType( type );
				var description = library.GetType( type );
				Assert.AreEqual( expected.Name, description.Title );
				Assert.AreEqual( expected.Icon, description.Icon );
				Assert.AreEqual( expected.Group, description.Group );
			}

			Assert.AreEqual( "bolt", library.GetType<First>().Icon );
			Assert.AreEqual( "home", library.GetType<Second>().Icon );
		}
		finally
		{
			library.Dispose();
		}
	}
}
