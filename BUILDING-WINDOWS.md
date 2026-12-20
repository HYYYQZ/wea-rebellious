# 在 Windows 上从源码构建 WEA

需要 Windows 11 x64 和 .NET 8 SDK。只装 .NET Desktop Runtime 可以运行成品，不能从源码构建。

在仓库根目录打开 PowerShell：

```powershell
dotnet --list-sdks
& .\scripts\build-fluent.ps1 -Publish
```

脚本会用 PATH 上的 `dotnet.exe`。SDK 没加到 PATH 时，也可以显式指定：

```powershell
& .\scripts\build-fluent.ps1 -Publish -DotnetExe 'C:\Program Files\dotnet\dotnet.exe'
```

首次构建需要通过 NuGet 还原项目依赖。Release 文件在 `bin/fluent-release/`，入口是 `WEA.exe`。不加 `-Publish` 则只做普通构建。

## 构建输出不等于发布包

- 这是依赖系统运行时的 x64 构建。运行成品需要 .NET 8 Desktop Runtime x64，无须安装 SDK。
- ADB、匹配的 scrcpy 和 Android APK 不由这个脚本打包。USB 联测按对应版本的说明准备，不要把任意版本的二进制混入。
- 打包时一并保留 `LICENSE`、`LICENSE-SCOPE.md` 和 `packaging/licenses/windows/` 下的 Windows 第三方许可与声明。第三方组件维持各自许可；这一步不替代分发清单与最终验收。

[构建 Windows EXE 安装器](packaging/installer/README.md)
