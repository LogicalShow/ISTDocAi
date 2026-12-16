using ISTDocAi.Provisioning;
using NUnit.Framework;

namespace ISTDocAi.Tools.Tests;

public sealed class ServerConnectionStringTests : GuardedToolTests
{
    [Test]
    public void Redaction_preserves_quoted_non_password_values_and_masks_each_password_occurrence()
    {
        const string input = """Server=.;DB=DocAi;UID=Service;Password='first;value';App="DocAi;Password=label";pWd="second;""value";PWD=""";
        const string expected = """Server=.;DB=DocAi;UID=Service;Password=********;App="DocAi;Password=label";pWd=********;PWD=********""";
        Assert.That(ServerConnectionString.MaskPassword(input), Is.EqualTo(expected));
    }

    [Test]
    public void Redaction_clears_malformed_input_with_an_unclosed_password_quote()
    {
        const string input = "Server=.;Database=DocAi;UID=Service;Password='unfinished;value";
        Assert.That(ServerConnectionString.MaskPassword(input), Is.Empty);
    }

    [TestCase("Pwd=")]
    [TestCase("Password=''")]
    [TestCase("Password=\"unfinished;value")]
    public void Password_keyword_is_refused_even_if_value_is_empty_or_malformed(string field)
    {
        var error = Assert.Throws<CliRefusal>(() =>
            ServerConnectionString.Parse("Server=.;Database=DocAi;UID=Service;" + field, fromCommandLine: true));
        Assert.That(error!.Message, Does.StartWith("Remove the password from --connection-string."));
    }

    [Test]
    public void Password_text_inside_a_quoted_value_is_allowed_on_the_command_line()
    {
        var parsed = ServerConnectionString.Parse(
            "Server=.;Database=DocAi;UID=Service;App='DocAi;Password=label'", fromCommandLine: true);
        Assert.That(parsed.ApplicationName, Is.EqualTo("DocAi;Password=label"));
        Assert.That(parsed.Password, Is.Null);
    }

    [TestCase("Integrated Security=true\0", "The connection string is not valid.")]
    [TestCase("Integrated Security=true;App='DocAi\t'", "Application Name")]
    public void Control_characters_are_refused(string fields, string message)
    {
        var error = Assert.Throws<CliRefusal>(() => ServerConnectionString.Parse("Server=.;Database=DocAi;" + fields));
        Assert.That(error!.Message, Does.StartWith(message));
    }

    [TestCase("yes", "Mandatory")]
    [TestCase("no", "Optional")]
    public void Sqlclient_synonyms_and_encrypt_values_are_normalized(string encrypt, string expected)
    {
        var parsed = ServerConnectionString.Parse(
            $"Network Address=.;Database=DocAi;Trusted_Connection=SSPI;Encrypt={encrypt};Connection Timeout=27;App=DocAi");
        Assert.Multiple(() =>
        {
            Assert.That(parsed.Server, Is.EqualTo("."));
            Assert.That(parsed.SqlLogin, Is.Null);
            Assert.That(parsed.Encrypt, Is.EqualTo(expected));
            Assert.That(parsed.ConnectTimeout, Is.EqualTo(27));
            Assert.That(parsed.ApplicationName, Is.EqualTo("DocAi"));
        });
    }

    [TestCase('"')]
    [TestCase('\'')]
    public void Outer_quotes_and_whitespace_are_removed_without_changing_inner_password_syntax(char quote)
    {
        var input = $"  {quote}Server=.;Database=DocAi;User ID=service;Password=\"a;b\"{quote}  ";
        var parsed = ServerConnectionString.Parse(input);

        Assert.That(parsed.Password, Is.EqualTo("a;b"));
        Assert.That(ServerConnectionString.MaskPassword(input),
            Is.EqualTo($"  {quote}Server=.;Database=DocAi;User ID=service;Password=********{quote}  "));
    }

    [TestCase("left&amp;right", "left&right")]
    [TestCase("&quot;left;right&quot;", "left;right")]
    [TestCase("&apos;left=right&apos;", "left=right")]
    [TestCase("left&lt;middle&gt;right", "left<middle>right")]
    public void XML_escapes_are_decoded_for_parsing_and_the_original_echo_is_redacted(string encodedPassword, string password)
    {
        var input = $"Server=.;Database=DocAi;UID=service;App=Original&amp;Name;PWD={encodedPassword};Encrypt=True";
        var console = new ServerSetupTests.Input();
        var parsed = ServerConnectionString.Parse(input, console: console);

        Assert.That(parsed.ApplicationName, Is.EqualTo("Original&Name"));
        Assert.That(parsed.Password, Is.EqualTo(password));
        Assert.That(console.Output, Is.EqualTo(new[] { "NOTE: Replaced XML escapes copied from Web.config (&amp; becomes &)." }));
        Assert.That(ServerConnectionString.MaskPassword(input),
            Is.EqualTo("Server=.;Database=DocAi;UID=service;App=Original&amp;Name;PWD=********;Encrypt=True"));
    }

    [Test]
    public void JSON_backslashes_are_fixed_only_in_the_server_name()
    {
        const string input = """Server=.\\SQLEXPRESS;Database=DocAi;UID=service;Password="part\\secret";Application Name="app\\name" """;
        var console = new ServerSetupTests.Input();
        var parsed = ServerConnectionString.Parse(input, console: console);

        Assert.That(parsed.Server, Is.EqualTo(@".\SQLEXPRESS"));
        Assert.That(parsed.Password, Is.EqualTo(@"part\\secret"));
        Assert.That(parsed.ApplicationName, Is.EqualTo(@"app\\name"));
        Assert.That(console.Output, Is.EqualTo(new[] { @"NOTE: Replaced \\ with \ in the server name (JSON writes one backslash as two)." }));
    }

    [Test]
    public void Command_line_accepts_pasted_quoting_and_escapes_but_still_refuses_a_password_keyword()
    {
        const string windows = """  'Server=.\\SQLEXPRESS;Database=DocAi;Integrated Security=True;Application Name=App&amp;Name'  """;
        var console = new ServerSetupTests.Input();
        var parsed = ServerConnectionString.Parse(windows, fromCommandLine: true, console: console);
        Assert.That(parsed.Server, Is.EqualTo(@".\SQLEXPRESS"));
        Assert.That(parsed.ApplicationName, Is.EqualTo("App&Name"));
        Assert.That(console.Output, Has.Count.EqualTo(2));

        const string sql = """ "Server=.;Database=DocAi;UID=service;Pwd=&quot;PRIVATE;a=b&quot;" """;
        var error = Assert.Throws<CliRefusal>(() => ServerConnectionString.Parse(sql, fromCommandLine: true, console: console));
        Assert.That(error!.Message, Does.StartWith("Remove the password from --connection-string.").And.Not.Contain("PRIVATE"));
        Assert.That(console.RenderedOutput, Does.Not.Contain("PRIVATE"));
    }
}
