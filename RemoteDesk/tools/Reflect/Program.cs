using System.Reflection;
using Vortice.Direct3D11;
foreach (var m in typeof(D3D11).GetMethods(BindingFlags.Public|BindingFlags.Static))
{
    if (m.Name != "D3D11CreateDevice") continue;
    Console.WriteLine(m.ReturnType.Name + " (" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name + (p.IsOut?" out":""))) + ")");
}
