using Taiverns.Worker.Plugins.AcestepCpp;
using Taiverns.Worker.Plugins.Bloodshot;
using Taiverns.Worker.Plugins.LlamaCpp;
using Taiverns.Worker.Plugins.Onnx;
using Taiverns.Worker.Plugins.Pixal3dCpp;
using Taiverns.Worker.Plugins.Sa3Cpp;
using Taiverns.Worker.Plugins.StableDiffusionCpp;
using Taiverns.Worker.Plugins.TrellisCpp;
using Taiverns.Worker.Plugins.Unirig;

namespace Taiverns.Worker.Plugins;

/// <summary>
/// The plugins built into the worker, each in a folder of its own under Plugins/ (CONTEXT.md, decision 21). A machine turns
/// on the ones it wants by name. The test plugin lives with the tests, which hand it to the worker.
/// </summary>
public static class BuiltInPlugins
{
    public static IReadOnlyList<Func<IPlugin>> All { get; } = [() => new StableDiffusionCppPlugin(), () => new OnnxPlugin(), () => new TrellisCppPlugin(), () => new Pixal3dCppPlugin(), () => new UnirigPlugin(), () => new Sa3CppPlugin(), () => new AcestepCppPlugin(), () => new LlamaCppPlugin(), () => new BloodshotPlugin()];
}
