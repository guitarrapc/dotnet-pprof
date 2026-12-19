using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Tests;

public class NameTests
{
    [Theory]
    [InlineData("S_P_CoreLib_System_Collections_Generic_List_1<Int32>__Add", "System.Collections.Generic.List<Int32>.Add")]
    [InlineData("System_Security_Cryptography_System_Security_Cryptography_SHA256__HashData_0", "System.Security.Cryptography.SHA256.HashData")]
    [InlineData("NativeAotSample_NativeAotSample_Work__IsPrime", "NativeAotSample.Work.IsPrime")]
    [InlineData("memcpy", "memcpy")]
    [InlineData("__libc_start_main", "__libc_start_main")]
    public void NativeAot_symbols_become_CSharp_like_names(string raw, string expected) =>
        Assert.Equal(expected, NameFormatter.Format(raw));

    [Theory]
    [InlineData("instance int64 [App] Ns.Type+Nested::Method(int32)[QuickJitted]", "Ns.Type+Nested.Method", "instance int64 [App] Ns.Type+Nested::Method(int32)")]
    [InlineData("void [System.Private.CoreLib] System.Threading.Thread::StartCallback()[PreJIT]", "System.Threading.Thread.StartCallback", "void [System.Private.CoreLib] System.Threading.Thread::StartCallback()")]
    [InlineData("class [System.Runtime]System.String [App] A.B::C()[OptimizedTier1OSR]", "A.B.C", "class [System.Runtime]System.String [App] A.B::C()")]
    public void Runtime_jitdump_names_become_the_profile_names(string raw, string function, string systemName)
    {
        Assert.True(ClrNames.TryFormat(raw, out var f, out var s));
        Assert.Equal((function, systemName), (f, s));
    }

    [Theory]
    [InlineData("stub<1>")]
    [InlineData("[App] NoColons")]
    public void Other_jitdump_names_stay(string raw)
    {
        Assert.False(ClrNames.TryFormat(raw, out var f, out _));
        Assert.Equal(raw, f);
    }

    [Theory]
    [InlineData("Catalog.Search(class System.String)", "Catalog.Search")]
    [InlineData("A.B.M(class System.Func`2<int32,class System.Tuple`2<int32,int32>>)", "A.B.M")]
    [InlineData("NoParams", "NoParams")]
    public void Short_names_drop_the_parameter_list(string full, string expected) =>
        Assert.Equal(expected, ProfileConverter.ShortName(full));
}
