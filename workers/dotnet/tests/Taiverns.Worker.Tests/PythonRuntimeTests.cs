using System.Text;
using System.Text.Json.Nodes;
using Taiverns.Worker.Engines;

namespace Taiverns.Worker.Tests;

public sealed class PythonRuntimeTests
{
    private static MemoryStream Json(JsonNode node) => new(Encoding.UTF8.GetBytes(node.ToJsonString()));

    [Fact]
    public void A_wheel_is_kept_in_the_packages_folder_under_its_own_file_name_unescaped()
    {
        var url = "https://download.example/whl/my_package-2.7.0%2Bcu126-cp311-cp311-win_amd64.whl";
        var list = new JsonArray(new JsonObject { ["name"] = "my-package", ["version"] = "2.7.0+cu126", ["url"] = url, ["sha256"] = new string('a', 64), ["size"] = 12 });

        var wheel = Assert.Single(PythonRuntime.Wheels(Json(list)));

        Assert.Equal((new Uri(url), new string('a', 64), 12L), (wheel.Url, wheel.Sha256, wheel.Size));
        Assert.Equal($"{PythonRuntime.Packages}/my_package-2.7.0+cu126-cp311-cp311-win_amd64.whl", wheel.Keep);
    }

    [Fact]
    public void A_programs_source_files_are_kept_at_their_paths_in_its_repository_under_the_folder_given()
    {
        var commit = new string('c', 40);
        var list = new JsonObject
        {
            ["commit"] = commit,
            ["files"] = new JsonArray(new JsonObject { ["path"] = "src/data/extract.py", ["url"] = "https://source.example/src/data/extract.py", ["sha256"] = new string('b', 64), ["size"] = 3 }),
        };

        var (pinned, files) = PythonRuntime.Source(Json(list), "my-program");

        Assert.Equal(commit, pinned);
        Assert.Equal("my-program/src/data/extract.py", Assert.Single(files).Keep);
    }

    [Fact]
    public void What_the_runtimes_python_and_its_packages_keep_goes_in_the_folder_given_and_hugging_face_is_never_asked()
    {
        var home = Directory.CreateTempSubdirectory("taiverns-python-home-");
        try
        {
            var environment = PythonRuntime.Environment(home);

            foreach (var name in (string[])["HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "XDG_CACHE_HOME", "TMP", "TEMP", "TMPDIR", "HF_HOME", "TORCH_HOME", "CUDA_CACHE_PATH", "TRITON_CACHE_DIR", "BLENDER_USER_RESOURCES"])
            {
                Assert.StartsWith(home.FullName, environment[name], StringComparison.Ordinal);
                Assert.True(Directory.Exists(environment[name]), name);
            }
            Assert.Equal("1", environment["PYTHONNOUSERSITE"]);
            Assert.Equal("1", environment["HF_HUB_OFFLINE"]);
            Assert.Equal("", environment["PYTHONPATH"]);
        }
        finally { home.Delete(recursive: true); }
    }

    [Fact]
    public async Task Installing_needs_the_builds_python_and_its_wheels()
    {
        var folder = Directory.CreateTempSubdirectory("taiverns-pip-");
        try
        {
            await Assert.ThrowsAsync<EngineException>(() => new PipInstall().FinishAsync(folder, CancellationToken.None));
            var python = new FileInfo(PythonRuntime.Executable(folder));
            python.Directory!.Create();
            await File.WriteAllTextAsync(python.FullName, "");
            await Assert.ThrowsAsync<EngineException>(() => new PipInstall().FinishAsync(folder, CancellationToken.None));
        }
        finally { folder.Delete(recursive: true); }
    }
}
