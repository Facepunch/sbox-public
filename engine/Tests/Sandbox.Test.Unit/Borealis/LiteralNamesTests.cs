namespace BorealisTests;

/// <summary>
/// Addon codegen turns <c>Attributes.Set( "Itemz", x )</c> into <see cref="StringToken.Literal"/>, which keeps only the hash:
/// a name nothing else registered couldn't be named again, so the renderer dropped it unseen and its binding checks never
/// saw the misspelling. Development builds keep the spelling (<see cref="StringToken.KeepLiteralNames"/>).
/// </summary>
[TestClass]
public class LiteralNamesTests
{
	[TestMethod]
	public void LiteralsKeepTheirSpellingInDevelopmentBuilds()
	{
		var keep = StringToken.KeepLiteralNames;
		try
		{
			// A spelling nothing has registered, with the hash codegen would bake in
			var name = $"Itemz{System.Guid.NewGuid():N}";
			var hash = name.MurmurHash2( true );

			StringToken.KeepLiteralNames = false;
			var token = StringToken.Literal( name, hash );
			Assert.IsFalse( StringToken.TryLookup( token.Value, out _ ), "shipped builds keep only the hash" );

			StringToken.KeepLiteralNames = true;
			token = StringToken.Literal( name, hash );
			Assert.IsTrue( StringToken.TryLookup( token.Value, out var spelled ) );
			Assert.AreEqual( name, spelled );
		}
		finally
		{
			StringToken.KeepLiteralNames = keep;
		}
	}
}
