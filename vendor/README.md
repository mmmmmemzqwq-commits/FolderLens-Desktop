# 用于构建的本地 SDK

`feed/microsoft.web.webview2.1.0.3537.50.nupkg` 是 Microsoft.Web.WebView2 1.0.3537.50 的原始签名 NuGet 包，SHA-256 为 `5EA526BBD728ADDA0DA4D31219267E96460494A427E4894C4E09D9F320F4B9AA`。发布脚本先核此哈希，再从本地 feed 还原；它不是终端用户所需的 WebView2 Runtime 安装器。

SDK 的 LICENSE.txt 和 NOTICE.txt 在 nupkg 内；发布脚本将两份通知复制到便携包的 licenses 目录。
