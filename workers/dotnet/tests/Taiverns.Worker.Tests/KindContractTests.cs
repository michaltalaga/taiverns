using System.Text.Json.Nodes;
using Taiverns.Worker.Plugins;

namespace Taiverns.Worker.Tests;

/// <summary>The kinds' contracts (kinds/ at the repository's root), and how a todo's input is checked against one.</summary>
public sealed class KindContractTests
{
    [Fact]
    public void Every_kind_a_built_in_plugin_runs_has_a_contract_that_names_exactly_the_settings_the_plugin_reads()
    {
        foreach (var plugin in BuiltInPlugins.All.Select(create => create()))
        {
            foreach (var kind in plugin.Kinds)
            {
                var contract = KindContracts.Find(kind);

                Assert.True(contract is not null, $"{kind}, which {PluginNames.Of(plugin)} runs, has no contract in kinds/.");
                Assert.Equal(plugin.InputKeys(kind)!.Order(StringComparer.Ordinal), contract.Settings.Order(StringComparer.Ordinal));
            }
        }
    }

    [Fact]
    public void Each_kind_has_one_contract_which_says_what_it_does_takes_and_gives()
    {
        Assert.NotEmpty(KindContracts.All);
        Assert.Equal(KindContracts.All.Count, KindContracts.All.Select(contract => contract.Kind).Distinct().Count());
        Assert.All(KindContracts.All, contract =>
        {
            Assert.False(string.IsNullOrWhiteSpace(contract.About));
            Assert.False(string.IsNullOrWhiteSpace(contract.Files));
            Assert.False(string.IsNullOrWhiteSpace(contract.Loot));
            Assert.Equal("object", contract.Input["type"]!.GetValue<string>());
            Assert.Equal("object", contract.Output["type"]!.GetValue<string>());
        });
    }

    [Fact]
    public void A_contract_whose_file_is_named_after_another_kind_is_refused()
    {
        var document = JsonNode.Parse("""{ "kind": "image.generate", "about": "a", "files": "b", "input": { "type": "object" }, "output": { "type": "object" }, "loot": "c" }""");

        Assert.Equal("image.generate", KindContracts.Parse(document, "image.generate").Kind);
        Assert.Throws<InvalidDataException>(() => KindContracts.Parse(document, "image.edit"));
    }

    /// <summary>A contract of the test's own, of every shape of setting the contracts use.</summary>
    private static KindContract Contract { get; } = new("my.kind", "Does something.", "None.", JsonNode.Parse("""
        {
          "type": "object",
          "properties": {
            "prompt": { "type": "string" },
            "steps": { "type": "integer", "minimum": 1, "maximum": 100 },
            "strength": { "type": "number", "exclusiveMinimum": 0, "maximum": 1 },
            "tiles": { "type": "boolean" },
            "fit": { "enum": ["crop", "pad"] },
            "mean": { "type": "array", "items": { "type": "number" }, "minItems": 3, "maxItems": 3 },
            "loras": { "type": "array", "items": { "type": "object", "properties": { "file": { "type": "string" } }, "required": ["file"], "additionalProperties": false } }
          },
          "required": ["prompt"],
          "additionalProperties": false
        }
        """)!.AsObject(), new JsonObject { ["type"] = "object" }, "Nothing.");

    private static IReadOnlyList<string> Problems(string input) => Contract.Problems(JsonNode.Parse(input));

    [Fact]
    public void An_input_that_fits_its_contract_has_no_problem_and_a_setting_given_as_null_is_one_not_given()
    {
        Assert.Empty(Problems("""{ "prompt": "a tavern", "steps": 20, "strength": 0.5, "tiles": true, "fit": "pad", "mean": [0.5, 0.5, 0.5], "loras": [{ "file": "abc" }] }"""));
        Assert.Empty(Problems("""{ "prompt": "a tavern", "steps": null }"""));
    }

    [Fact]
    public void An_input_that_lacks_a_setting_it_needs_says_which_and_no_input_is_an_empty_one()
    {
        Assert.Contains("prompt", Assert.Single(Problems("""{ "steps": 20 }""")));
        Assert.Contains("prompt", Assert.Single(Contract.Problems(null)));
    }

    [Fact]
    public void A_setting_the_kind_doesnt_take_is_named_with_those_it_takes()
    {
        var problem = Assert.Single(Problems("""{ "prompt": "a tavern", "stpes": 20 }"""));

        Assert.Contains("stpes", problem);
        Assert.Contains("steps", problem);
    }

    [Fact]
    public void Each_setting_of_the_wrong_kind_or_out_of_its_range_is_a_problem_of_its_own_which_names_it()
    {
        foreach (var (input, setting) in new[]
        {
            ("""{ "prompt": 7 }""", "prompt"),
            ("""{ "prompt": "a", "steps": 2.5 }""", "steps"),
            ("""{ "prompt": "a", "steps": 0 }""", "steps"),
            ("""{ "prompt": "a", "steps": 101 }""", "steps"),
            ("""{ "prompt": "a", "strength": 0 }""", "strength"),
            ("""{ "prompt": "a", "tiles": "yes" }""", "tiles"),
            ("""{ "prompt": "a", "fit": "stretch" }""", "fit"),
            ("""{ "prompt": "a", "mean": [0.5, 0.5] }""", "mean"),
            ("""{ "prompt": "a", "mean": "grey" }""", "mean"),
            ("""{ "prompt": "a", "loras": [{ "file": "abc", "weight": 1 }] }""", "weight"),
            ("""{ "prompt": "a", "loras": [{}] }""", "file"),
        })
        {
            Assert.Contains(setting, Assert.Single(Problems(input)));
        }
        Assert.Equal(2, Problems("""{ "prompt": "a", "steps": 0, "fit": "stretch" }""").Count);
    }
}
