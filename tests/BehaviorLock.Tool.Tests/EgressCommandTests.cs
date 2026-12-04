namespace BehaviorLock.Tool.Tests;

/// <summary>
/// The command <c>egress</c> turns the <c>http:</c> entries of profile files into an allowlist for the network.
/// </summary>
public sealed class EgressCommandTests : IDisposable
{
    private const string Profile =
        """
        {
          "$database": [ "Microsoft.EntityFrameworkCore.Sqlite 11.0.0" ],
          "POST /orders": [
            "caller: signed in, no role",
            "http: POST https://payments.example.com",
            "sql: INSERT INTO Orders (Total) VALUES (?)"
          ],
          "POST /webhooks/test": [
            "http: GET https://hooks.example.com",
            "http: POST https://payments.example.com"
          ],
          "job nightly-export": [
            "http: PUT http://files.example.com:8080"
          ]
        }
        """;

    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-tool-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void The_list_has_each_host_and_port_once_in_a_fixed_order()
    {
        var run = Run("egress", File("behavior.lock.json", Profile));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("files.example.com:8080\nhooks.example.com:443\npayments.example.com:443\n", run.Output);
        Assert.Empty(run.Error);
    }

    [Fact]
    public void The_approved_file_adds_its_calls_to_the_calls_of_the_profile()
    {
        var approved = """{ "GET /reports": [ "http: GET https://reports.example.com", "http: GET https://hooks.example.com" ] }""";

        var run = Run("egress", File("behavior.lock.json", Profile), File("behavior.lock.approved.json", approved));

        Assert.Equal(
            "files.example.com:8080\nhooks.example.com:443\npayments.example.com:443\nreports.example.com:443\n",
            run.Output);
    }

    [Fact]
    public void A_scheme_gives_its_usual_port_and_the_same_host_can_have_two_ports()
    {
        var profile = """{ "GET /a": [ "http: GET http://api.example.com", "http: GET https://api.example.com", "http: GET https://api.example.com:8443" ] }""";

        var run = Run("egress", File("behavior.lock.json", profile));

        Assert.Equal("api.example.com:80\napi.example.com:443\napi.example.com:8443\n", run.Output);
    }

    [Fact]
    public void A_profile_without_an_outbound_call_gives_an_empty_list()
    {
        var run = Run("egress", File("behavior.lock.json", """{ "GET /a": [ "caller: anonymous", "sql: SELECT 1" ] }"""));

        Assert.Equal(0, run.ExitCode);
        Assert.Empty(run.Output);
    }

    [Fact]
    public void The_json_format_names_the_endpoints_of_each_address()
    {
        var run = Run("egress", File("behavior.lock.json", Profile), "--format", "json", "--allow", "db.internal:5432");

        Assert.Equal(
            """
            [
              {
                "host": "db.internal",
                "port": 5432,
                "endpoints": []
              },
              {
                "host": "files.example.com",
                "port": 8080,
                "endpoints": [
                  "job nightly-export"
                ]
              },
              {
                "host": "hooks.example.com",
                "port": 443,
                "endpoints": [
                  "POST /webhooks/test"
                ]
              },
              {
                "host": "payments.example.com",
                "port": 443,
                "endpoints": [
                  "POST /orders",
                  "POST /webhooks/test"
                ]
              }
            ]

            """.ReplaceLineEndings("\n"),
            run.Output);
    }

    [Fact]
    public void The_option_allow_adds_an_address_that_no_profile_has()
    {
        var run = Run(
            "egress", File("behavior.lock.json", """{}"""),
            "--allow", "DB.Internal:5432", "--allow", "10.0.0.7:6379", "--allow", "[2001:DB8::1]:6379");

        Assert.Equal("10.0.0.7:6379\n[2001:db8::1]:6379\ndb.internal:5432\n", run.Output);
    }

    [Theory]
    [InlineData("db.internal")]
    [InlineData("db.internal:0")]
    [InlineData("db.internal:70000")]
    [InlineData("db.internal:+80")]
    [InlineData(":5432")]
    [InlineData("db internal:5432")]
    [InlineData("user@db.internal:5432")]
    [InlineData("db.internal/path:5432")]
    [InlineData("db\".internal:5432")]
    public void An_address_of_allow_must_be_a_host_and_a_port(string address)
    {
        var run = Run("egress", File("behavior.lock.json", Profile), "--allow", address);

        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Output);
        Assert.Contains($"Cannot read the address '{address}' of --allow", run.Error);
    }

    [Fact]
    public void The_cilium_format_is_a_policy_with_one_rule_per_kind_and_port()
    {
        var profile = """{ "GET /a": [ "http: GET https://10.1.2.3", "http: GET https://[2001:db8::5]", "http: GET http://files.example.com:8080" ] }""";

        var run = Run(
            "egress", File("behavior.lock.json", Profile), File("more.json", profile),
            "--format", "cilium", "--selector", "app=shop-api", "--selector", "tier=web",
            "--name", "shop-api-egress", "--namespace", "shop", "--allow", "10.0.0.7:5432");

        Assert.Equal(0, run.ExitCode);
        Assert.Empty(run.Error);
        Assert.Equal(
            """
            # Made by "behaviorlock egress" from: behavior.lock.json, more.json, --allow 10.0.0.7:5432
            # Do not edit this file. Change the profile and make the file again.
            apiVersion: cilium.io/v2
            kind: CiliumNetworkPolicy
            metadata:
              name: shop-api-egress
              namespace: shop
            spec:
              endpointSelector:
                matchLabels:
                  "app": "shop-api"
                  "tier": "web"
              egress:
                # DNS. Cilium learns the addresses of the names below from the answers.
                - toEndpoints:
                    - matchLabels:
                        "k8s:io.kubernetes.pod.namespace": kube-system
                        "k8s:k8s-app": kube-dns
                  toPorts:
                    - ports:
                        - port: "53"
                          protocol: ANY
                      rules:
                        dns:
                          - matchPattern: "*"
                - toFQDNs:
                    - matchName: "hooks.example.com"
                    - matchName: "payments.example.com"
                  toPorts:
                    - ports:
                        - port: "443"
                          protocol: TCP
                - toFQDNs:
                    - matchName: "files.example.com"
                  toPorts:
                    - ports:
                        - port: "8080"
                          protocol: TCP
                - toCIDR:
                    - "10.1.2.3/32"
                    - "2001:db8::5/128"
                  toPorts:
                    - ports:
                        - port: "443"
                          protocol: TCP
                - toCIDR:
                    - "10.0.0.7/32"
                  toPorts:
                    - ports:
                        - port: "5432"
                          protocol: TCP

            """.ReplaceLineEndings("\n"),
            run.Output);
    }

    [Fact]
    public void The_cilium_format_needs_the_labels_of_the_pods()
    {
        var run = Run("egress", File("behavior.lock.json", Profile), "--format", "cilium");

        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Output);
        Assert.Contains("--selector app=shop-api", run.Error);
    }

    [Fact]
    public void The_cilium_format_leaves_out_what_a_policy_cannot_express_and_says_so()
    {
        var profile = """{ "GET /a": [ "http: GET http://localhost:5000", "http: GET http://127.0.0.1:5001", "http: GET http://inventory", "http: GET http://stock.shop.svc.cluster.local:8080", "http: GET https://hooks.example.com" ] }""";
        var file = File("behavior.lock.json", profile);

        var policy = Run("egress", file, "--format", "cilium", "--selector", "app=shop-api", "--no-dns-rule");
        var list = Run("egress", file);

        Assert.Equal(0, policy.ExitCode);
        Assert.DoesNotContain("localhost", policy.Output);
        Assert.DoesNotContain("127.0.0.1", policy.Output);
        Assert.DoesNotContain("inventory", policy.Output);
        Assert.DoesNotContain("stock", policy.Output);
        Assert.DoesNotContain("kube-dns", policy.Output);
        Assert.Contains("- matchName: \"hooks.example.com\"", policy.Output);

        Assert.Contains("warning: localhost:5000 is left out: it is an address of the machine itself", policy.Error);
        Assert.Contains("warning: 127.0.0.1:5001 is left out", policy.Error);
        Assert.Contains("warning: inventory:80 is left out: it looks like a service of the cluster", policy.Error);
        Assert.Contains("warning: stock.shop.svc.cluster.local:8080 is left out", policy.Error);

        // The plain list is for any firewall, so it keeps every address.
        Assert.Equal(
            "127.0.0.1:5001\nhooks.example.com:443\ninventory:80\nlocalhost:5000\nstock.shop.svc.cluster.local:8080\n",
            list.Output);
        Assert.Empty(list.Error);
    }

    [Fact]
    public void A_policy_without_a_rule_is_refused()
    {
        // Cilium does not block anything for a policy that has no rule.
        var run = Run(
            "egress", File("behavior.lock.json", """{}"""), "--format", "cilium", "--selector", "app=shop-api", "--no-dns-rule");

        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Output);
        Assert.Contains("The policy would have no rule", run.Error);
    }

    [Theory]
    [InlineData("--selector", "app")]
    [InlineData("--selector", "=shop")]
    [InlineData("--selector", "app=shop\"\n  evil: true")]
    [InlineData("--selector", "app=shop api")]
    [InlineData("--name", "Shop")]
    [InlineData("--name", "shop\nspec: {}")]
    [InlineData("--namespace", "shop # x")]
    public void A_value_that_does_not_fit_into_the_policy_is_refused(string option, string value)
    {
        var run = Run("egress", File("behavior.lock.json", Profile), "--format", "cilium", "--selector", "app=shop-api", option, value);

        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Output);
    }

    [Theory]
    [InlineData("http: GET")]
    [InlineData("http: GET hooks.example.com")]
    [InlineData("http: GET ftp://hooks.example.com")]
    [InlineData("http: GET https://hooks.example.com/path")]
    [InlineData("http: GET https://user@hooks.example.com")]
    [InlineData("http: GET https://hooks.example.com extra")]
    public void An_outbound_call_that_the_tool_cannot_read_is_an_error(string entry)
    {
        // To leave the call out would make the network block a legal call.
        var profile = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string[]> { ["GET /a"] = [entry] });

        var run = Run("egress", File("behavior.lock.json", profile));

        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Output);
        Assert.Contains($"Cannot read the entry '{entry}' of 'GET /a'", run.Error);
    }

    [Fact]
    public void A_missing_file_and_a_file_that_is_not_a_profile_are_errors()
    {
        var missing = Run("egress", Path.Combine(_directory, "none.json"));
        var wrong = Run("egress", File("wrong.json", "[ 1, 2 ]"));

        Assert.Equal(1, missing.ExitCode);
        Assert.Contains("Cannot read the file", missing.Error);
        Assert.Equal(1, wrong.ExitCode);
        Assert.Contains("is not a profile", wrong.Error);
    }

    [Theory]
    [InlineData("", "is not a profile: the file is empty.")]
    [InlineData("  \n", "is not a profile: the file is empty.")]
    [InlineData("[ 1, 2 ]", "is not a profile at line 1, position 2: The JSON value could not be converted")]
    [InlineData("{ \"GET /a\": [ 1 ] }", "is not a profile at line 1, position 16: The JSON value could not be converted to System.String. Path: $['GET /a'][0].")]
    [InlineData("{ \"GET /a\": [ \"http: GET https://a.example.com\", ] }", "is not a profile at line 1, position 50: The JSON array contains a trailing comma")]
    [InlineData("{\n  \"GET /a\": [\n    \"http: GET https://a.example.com\"\n  }\n}", "is not a profile at line 4, position 3: '}' is invalid")]
    public void A_file_that_is_not_a_profile_gives_an_error_with_its_full_path_and_the_place(string content, string problem)
    {
        var path = File("broken.json", content);

        var run = Run("egress", path);

        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Output);
        Assert.Contains($"The file '{path}' {problem}", run.Error);
        Assert.DoesNotContain("LineNumber", run.Error);
        Assert.Contains("Correct the file, or record the profile again.", run.Error);
    }

    [Fact]
    public void The_format_key_is_not_an_endpoint()
    {
        // Every file that the guard writes starts with the key $format. Its value is a list of strings, like the others.
        var withFormat = "{ \"$format\": [ \"2\" ]," + Profile[1..];
        var approved = """{ "$format": [ "2" ], "GET /reports": [ "http: GET https://reports.example.com" ] }""";
        Assert.Contains("$format", withFormat);

        var run = Run("egress", File("behavior.lock.json", withFormat), File("approved.json", approved), "--format", "json");
        var plain = Run("egress", File("plain.json", Profile), File("approved-plain.json", approved.Replace("\"$format\": [ \"2\" ], ", "")), "--format", "json");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(plain.Output, run.Output);
        Assert.DoesNotContain("$format", run.Output);
    }

    [Fact]
    public void A_file_with_a_byte_order_mark_is_read()
    {
        var path = Path.Combine(_directory, "bom.json");
        System.IO.File.WriteAllText(path, Profile, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var run = Run("egress", path);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("files.example.com:8080\nhooks.example.com:443\npayments.example.com:443\n", run.Output);
    }

    [Fact]
    public void The_option_output_writes_a_file_and_nothing_else()
    {
        var target = Path.Combine(_directory, "egress.txt");

        var run = Run("egress", File("behavior.lock.json", Profile), "--output", target);

        Assert.Equal(0, run.ExitCode);
        Assert.Empty(run.Output);
        Assert.Equal("files.example.com:8080\nhooks.example.com:443\npayments.example.com:443\n", System.IO.File.ReadAllText(target));
    }

    [Fact]
    public void The_same_input_gives_the_same_text_each_time()
    {
        // The result is made for a commit and a diff, so the order of the files and options must not change it.
        var profile = File("behavior.lock.json", Profile);
        var approved = File("approved.json", """{ "GET /reports": [ "http: GET https://reports.example.com" ] }""");

        var first = Run("egress", profile, approved, "--allow", "b.internal:1", "--allow", "a.internal:1");
        var second = Run("egress", "--allow", "a.internal:1", approved, "--allow", "b.internal:1", profile);

        Assert.Equal(first.Output, second.Output);
    }

    [Theory]
    [InlineData]
    [InlineData("deploy")]
    [InlineData("egress")]
    [InlineData("egress", "--format")]
    [InlineData("egress", "x.json", "--format", "yaml")]
    [InlineData("egress", "x.json", "--verbose")]
    public void A_wrong_command_line_gives_an_error_and_the_exit_code_1(params string[] args)
    {
        if (args.Contains("x.json"))
        {
            args = [.. args.Select(arg => arg == "x.json" ? File("x.json", Profile) : arg)];
        }

        var run = Run(args);

        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Output);
        Assert.NotEmpty(run.Error);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("egress", "--help")]
    [InlineData("--version")]
    public void Help_and_version_go_to_the_standard_output(params string[] args)
    {
        var run = Run(args);

        Assert.Equal(0, run.ExitCode);
        Assert.NotEmpty(run.Output);
        Assert.Empty(run.Error);
        Assert.DoesNotContain('\r', run.Output);
    }

    private string File(string name, string content)
    {
        var path = Path.Combine(_directory, name);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    private static (int ExitCode, string Output, string Error) Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = Cli.Run(args, output, error);
        return (exitCode, output.ToString(), error.ToString());
    }
}
