using System;
using System.Diagnostics;

namespace ClaudeLink {
  public static class ProxyLauncher {
    public static ProcessStartInfo BuildStartInfo(string executable, string proxy, bool strictDns = false) {
      var info = new ProcessStartInfo(executable) {
        UseShellExecute = false,
        Arguments = "--proxy-server=" + proxy + " --proxy-bypass-list=\"localhost;127.0.0.1;[::1]\""
      };
      if (strictDns)
        info.Arguments += " --disable-features=DnsOverHttpsUpgrade,DohProviderCloudflare --disable-quic" +
          " --host-resolver-rules=\"MAP * ~NOTFOUND, EXCLUDE localhost, EXCLUDE 127.0.0.1, EXCLUDE [::1]\"";
      foreach (string key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" }) info.EnvironmentVariables[key] = proxy;
      info.EnvironmentVariables["NO_PROXY"] = "localhost,127.0.0.1,::1";
      info.EnvironmentVariables["NODE_USE_ENV_PROXY"] = "1";
      return info;
    }
  }
}
