namespace Taiverns.Worker.Plugins;

/// <summary>What engines say when memory runs out, on the GPU or in RAM: CUDA's, HIP's, Vulkan's, ggml's, the C++ library's and Windows'.</summary>
internal static class OutOfMemory
{
    private static readonly string[] Signs =
    [
        "out of memory", "outofmemory", "out_of_memory", "cudaerrormemoryallocation", "erroroutofdevicememory", "error_out_of_device_memory", "out_of_host_memory",
        "failed to allocate", "bad_alloc", "e_outofmemory", "0x8007000e", "alloc_failed", "not enough memory", "insufficient memory", "allocation failed", "unable to allocate",
        "cudamalloc failed", "exceeds the memory", "out of ram", "outofdevicememory", "memory allocation of size", "exceeds device memory",
    ];

    public static bool Says(string? text) => text is not null && Signs.Any(sign => text.Contains(sign, StringComparison.OrdinalIgnoreCase));
}
