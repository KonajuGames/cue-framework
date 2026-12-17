using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;

namespace Cue.Framework.Rendering;

public static unsafe class ShaderLoader
{
    /// <summary>
    /// The shaders in the output's Shaders folder, wrapped in a ShaderStages, which destroys the modules when disposed.
    /// Each is read as SPIR-V compiled ahead of time from the file beside it with .spv on the end (ui.vert.spv for
    /// ui.vert), as compiling GLSL takes a tenth of a second or so as the app starts; without one, the GLSL is
    /// compiled now (the stage comes from its extension).
    /// </summary>
    public static ShaderStages Load(Device device, string vertexFile, string fragmentFile)
    {
        VkShaderModule Module(string fileName)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Shaders", fileName);
            var compiled = path + ".spv";
            var spirv = File.Exists(compiled) ? File.ReadAllBytes(compiled) : Compile(path);
            return ShaderModuleExtensions.FromSpirv(device, spirv, null);
        }

        return new ShaderStages(
            device,
            [Presets.ShaderStage.Vertex(Module(vertexFile)), Presets.ShaderStage.Fragment(Module(fragmentFile))],
            null
        );
    }

    /// <summary>
    /// The GLSL file at <paramref name="path"/> compiled to SPIR-V, the stage from its extension: what's kept beside it
    /// as its .spv, and checked against it so the two can't drift apart.
    /// </summary>
    public static byte[] Compile(string path)
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.CompileFile(path, ShaderC.InferShaderKind(Path.GetFileName(path)), "main", options);
        return new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()).ToArray();
    }
}
