# Unit test of the co-op address filter (mod\NrftwLocal\CoopNet.cs): only loopback, and private addresses with the LAN option.
# Builds CoopNet.cs alone with a small test program in a temporary folder, then runs it. Needs no game. Exit code 0 = all cases pass.
# Usage: tools\tests\test-coopnet.ps1   (.NET SDK 8 in tools\bin\dotnet, put there by Rebuild.cmd, or on the PC)
$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$dotnet = Join-Path $repo 'tools\bin\dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) { $dotnet = 'dotnet' }
$src = Join-Path $repo 'mod\NrftwLocal\CoopNet.cs'
$dir = Join-Path ([IO.Path]::GetTempPath()) ("nrftw-coopnet-test-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force $dir | Out-Null
try {
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework><Nullable>disable</Nullable><ImplicitUsings>disable</ImplicitUsings></PropertyGroup>
  <ItemGroup><Compile Include="$src" /></ItemGroup>
</Project>
"@ | Set-Content (Join-Path $dir 't.csproj') -Encoding UTF8
    @'
using System; using System.Net; using NrftwLocal;
static class T {
  static int fails, n;
  static void Check(string what, bool got, bool want) { n++; if (got != want) { fails++; Console.WriteLine($"FAILED {what}: {got} instead of {want}"); } else Console.WriteLine($"ok    {what} = {got}"); }
  static int Main() {
    string[] loop = { "127.0.0.1", "127.5.6.7", "::1" };
    string[] priv = { "10.0.0.1", "10.255.255.254", "172.16.0.1", "172.31.255.254", "192.168.0.49", "192.168.255.1" };
    string[] other = { "8.8.8.8", "203.0.113.5", "172.15.255.255", "172.32.0.1", "192.169.0.1", "11.0.0.1", "169.254.1.1", "224.0.0.1", "100.64.0.1", "0.0.0.0", "255.255.255.255", "2001:4860:4860::8888", "fe80::1" };
    foreach (var lan in new[] { false, true }) {
      foreach (var s in loop) Check($"peer {s} lan={lan}", CoopNet.PeerAllowed(IPAddress.Parse(s), lan), true);
      foreach (var s in priv) Check($"peer {s} lan={lan}", CoopNet.PeerAllowed(IPAddress.Parse(s), lan), lan);
      foreach (var s in other) Check($"peer {s} lan={lan}", CoopNet.PeerAllowed(IPAddress.Parse(s), lan), false);
      Check($"peer ::ffff:8.8.8.8 lan={lan}", CoopNet.PeerAllowed(IPAddress.Parse("::ffff:8.8.8.8"), lan), false);
      Check($"peer ::ffff:192.168.1.2 lan={lan}", CoopNet.PeerAllowed(IPAddress.Parse("::ffff:192.168.1.2"), lan), lan);
      Check($"endpoint 8.8.8.8:47015 lan={lan}", CoopNet.PeerAllowed(new IPEndPoint(IPAddress.Parse("8.8.8.8"), 47015), lan), false);
      string w;
      Check($"listen 127.0.0.1 lan={lan}", CoopNet.ParseBind("127.0.0.1", lan, out w) != null, true);
      Check($"listen empty (=127.0.0.1) lan={lan}", CoopNet.ParseBind("", lan, out w) != null, true);
      Check($"listen 0.0.0.0 lan={lan}", CoopNet.ParseBind("0.0.0.0", lan, out w) != null, lan);
      Check($"listen 192.168.0.49 lan={lan}", CoopNet.ParseBind("192.168.0.49", lan, out w) != null, lan);
      Check($"listen 8.8.8.8 lan={lan}", CoopNet.ParseBind("8.8.8.8", lan, out w) != null, false);
      Check($"listen DNS name lan={lan}", CoopNet.ParseBind("localhost", lan, out w) != null, false);
      Check($"host 127.0.0.1 lan={lan}", CoopNet.ParseHost("127.0.0.1", lan, out w) != null, true);
      Check($"host 10.1.2.3 lan={lan}", CoopNet.ParseHost("10.1.2.3", lan, out w) != null, lan);
      Check($"host 203.0.113.5 lan={lan}", CoopNet.ParseHost("203.0.113.5", lan, out w) != null, false);
      Check($"host 0.0.0.0 lan={lan}", CoopNet.ParseHost("0.0.0.0", lan, out w) != null, false);
      Check($"host DNS name lan={lan}", CoopNet.ParseHost("example.com", lan, out w) != null, false);
    }
    Console.WriteLine($"RESULT {n - fails}/{n} cases OK");
    return fails == 0 ? 0 : 1;
  }
}
'@ | Set-Content (Join-Path $dir 'T.cs') -Encoding UTF8
    & $dotnet build (Join-Path $dir 't.csproj') -c Release -o (Join-Path $dir 'out') --nologo -v q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "the test did not build (code $LASTEXITCODE)" }
    & $dotnet (Join-Path $dir 'out\t.dll')
    $code = $LASTEXITCODE
} finally {
    Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction SilentlyContinue
}
exit $code
