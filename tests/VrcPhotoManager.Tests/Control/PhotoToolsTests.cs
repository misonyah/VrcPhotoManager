using System.Reflection;
using ModelContextProtocol.Server;
using VrcPhotoManager.Mcp;
using Xunit;

namespace VrcPhotoManager.Tests.Control;

public class PhotoToolsTests
{
    /// <summary>The MCP SDK marks a parameter without a C# default as required in the tool schema,
    /// even a nullable one, and then rejects calls that leave it out.</summary>
    [Fact]
    public void NullableToolParameters_AreOptional()
    {
        var nullability = new NullabilityInfoContext();
        var missing = typeof(PhotoTools).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null)
            .SelectMany(m => m.GetParameters().Select(p => (Method: m.Name, Parameter: p)))
            .Where(x => nullability.Create(x.Parameter).WriteState == NullabilityState.Nullable
                        && !x.Parameter.HasDefaultValue)
            .Select(x => $"{x.Method}.{x.Parameter.Name}")
            .ToList();
        Assert.Empty(missing);
    }
}
