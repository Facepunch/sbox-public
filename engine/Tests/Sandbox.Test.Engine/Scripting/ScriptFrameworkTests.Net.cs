namespace ScriptingTests;

public partial class ScriptFrameworkTests
{
	/// <summary>
	/// Combines a base URL with a relative link and rejects an invalid absolute URI.
	/// </summary>
	[TestMethod]
	public void ScriptsResolveRelativeUris()
	{
		Check( """
			var root = new System.Uri("https://example.org/maps/");
			if (!System.Uri.TryCreate(root, "one?q=2", out var link))
			{
			    return false;
			}
			return link.Scheme == "https" && link.Host == "example.org" && link.AbsolutePath == "/maps/one" && link.Query == "?q=2" && !System.Uri.TryCreate("relative", System.UriKind.Absolute, out var bad);
			""" );
	}

	/// <summary>
	/// Reserved characters survive URL and HTML round trips.
	/// </summary>
	[TestMethod]
	public void ScriptsEncodeWebText()
	{
		Check( """
			var url = System.Net.WebUtility.UrlEncode("a + b");
			var html = System.Net.WebUtility.HtmlEncode("<tag>");
			return System.Net.WebUtility.UrlDecode(url) == "a + b" && html == "&lt;tag&gt;" && System.Net.WebUtility.HtmlDecode(html) == "<tag>";
			""" );
	}

	/// <summary>
	/// A JSON request body can be read back through the HTTP content extension.
	/// </summary>
	[TestMethod]
	public async System.Threading.Tasks.Task ScriptsRoundTripHttpJson()
	{
		var script = Game.Scripting.CreateScript( """
			var body = System.Net.Http.Json.JsonContent.Create<int>(42);
			return body.ReadFromJsonAsync<int>();
			""" );
		var result = script.RunAndReturn<System.Threading.Tasks.Task<int>>();
		Assert.IsNull( script.LastError, script.LastError?.ToString() );
		Assert.AreEqual( 42, await result );
	}

	/// <summary>
	/// Composes form and stream content into a multipart HTTP body.
	/// </summary>
	[TestMethod]
	public void ScriptsBuildUploadBodies()
	{
		Check( """
			using System.Net.Http;
			var values = new Dictionary<string,string>();
			values.Add("name", "two words");
			var form = new FormUrlEncodedContent(values);
			var part = new StreamContent(new System.IO.MemoryStream(new byte[3]));
			var body = new MultipartContent("mixed", "test-boundary");
			body.Add(form);
			body.Add(part);
			return form.Headers.ContentLength == 14 && part.Headers.ContentLength == 3 && body.Headers.ContentLength > 17;
			""" );
	}

	/// <summary>
	/// Reserved characters stay inside one path segment and round-trip through unescaping.
	/// </summary>
	[TestMethod]
	public void ScriptsEscapeUriComponents()
	{
		Check( """
			var raw = "a/b +";
			var segment = System.Uri.EscapeDataString(raw);
			return segment == "a%2Fb%20%2B" && System.Uri.UnescapeDataString(segment) == raw;
			""" );
	}

	/// <summary>
	/// All three content readers accept a token and preserve the response payload.
	/// </summary>
	[TestMethod]
	public async System.Threading.Tasks.Task ScriptsReadHttpContentWithCancellation()
	{
		using var content = new System.Net.Http.StringContent( "abc" );
		var text = Game.Scripting.CreateScript( "return content.ReadAsStringAsync(token);" );
		var bytes = Game.Scripting.CreateScript( "return content.ReadAsByteArrayAsync(token);" );
		var stream = Game.Scripting.CreateScript( "return content.ReadAsStreamAsync(token);" );
		using var source = new System.Threading.CancellationTokenSource();

		Assert.AreEqual( "abc", await text.With( "content", content ).With( "token", source.Token ).RunAndReturn<System.Threading.Tasks.Task<string>>() );
		CollectionAssert.AreEqual( "abc"u8.ToArray(), await bytes.With( "content", content ).With( "token", source.Token ).RunAndReturn<System.Threading.Tasks.Task<byte[]>>() );
		using var result = await stream.With( "content", content ).With( "token", source.Token ).RunAndReturn<System.Threading.Tasks.Task<System.IO.Stream>>();
		Assert.AreEqual( 97, result.ReadByte() );
	}

	/// <summary>
	/// A failed response exposes its HTTP status through the caught exception.
	/// </summary>
	[TestMethod]
	public void ScriptsCatchHttpRequestFailures()
	{
		Check( """
			var response = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
			try
			{
			    response.EnsureSuccessStatusCode();
			}
			catch (System.Net.Http.HttpRequestException error)
			{
			    return error.StatusCode == System.Net.HttpStatusCode.NotFound;
			}
			return false;
			""" );
	}

	/// <summary>
	/// Header lookup distinguishes a present multi-value header from an absent header.
	/// </summary>
	[TestMethod]
	public void ScriptsReadOptionalHttpHeaders()
	{
		Check( """
			var headers = new System.Net.Http.HttpResponseMessage().Headers;
			headers.Add("X-Score", "first");
			headers.Add("X-Score", "second");
			var present = headers.TryGetValues("x-score", out var values);
			var absent = headers.TryGetValues("X-Missing", out var missing);
			return present && values.Count() == 2 && !absent;
			""" );
	}

	/// <summary>
	/// Both overloads append response bytes at the destination position.
	/// </summary>
	[TestMethod]
	public async System.Threading.Tasks.Task ScriptsCopyHttpContentIntoStreams()
	{
		using var content = new System.Net.Http.ByteArrayContent( [7, 8] );
		using var output = new System.IO.MemoryStream();
		output.WriteByte( 4 );
		var copy = Game.Scripting.CreateScript( "return content.CopyToAsync(output);" );
		var first = copy.With( "content", content ).With( "output", output ).RunAndReturn<System.Threading.Tasks.Task>();
		Assert.IsNotNull( first, copy.LastError?.Message );
		await first;
		var copyWithToken = Game.Scripting.CreateScript( "return content.CopyToAsync(output, token);" );
		var second = copyWithToken.With( "content", content ).With( "output", output ).With( "token", System.Threading.CancellationToken.None )
			.RunAndReturn<System.Threading.Tasks.Task>();
		Assert.IsNotNull( second, copyWithToken.LastError?.Message );
		await second;
		CollectionAssert.AreEqual( new byte[] { 4, 7, 8, 7, 8 }, output.ToArray() );
	}
}
