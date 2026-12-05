# Pilot 5 Provider 验收

```powershell
dotnet run --project .\tests\Pilot5Provider\Pilot5Provider.csproj -c Release
```

只使用当前用户的临时目录、生成的假 Key、内存 HTTP handler 和 IPv4 回环临时端口，不读取实际 API 设置或访问公网。覆盖 DPAPI 复读与损坏恢复、同一 revision 的并发保存、改址时 Key 解绑、移除与清空、私密错误内容隔离、应答/取消限制、禁用重定向和 Cookie。

- Base URL 按填写的路径发送：`https://service.example/v1` 对应 `/v1/chat/completions`，没有前缀则使用 `/chat/completions`。粘贴完整接口也可；不探测其它地址。
- 测试连接最多等待 40 秒，AI 问答最多等待 120 秒，均可手动取消。回环服务直连；远程 HTTPS 使用系统代理设置，不由 FolderLens 提供代理凭据。

清空移除本应用保存的 Key；不会吊销服务商账户的 Key，或撤回已经发出的请求。
