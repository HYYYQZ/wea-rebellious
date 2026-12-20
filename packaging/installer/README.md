# 构建 Windows Alpha 安装器

本目录只包含 WEA 自有的 Inno Setup 脚本和安装说明。使用官方 Inno Setup 6.7.3（编译器 SHA-256：`9C73C3BAE7ED48D44112A0F48E66742C00090BDB5BEF71D9D3C056C66E97B732`）。简体中文翻译使用该发行标签下的 `ChineseSimplified.isl`（SHA-256：`7D544B9BB1D142CFA11F2E5D3CC8ABE2E55F8E066C5124E3772675AA236E1278`）。

在独立目录放入本目录的脚本及文本，将已经核对的 Windows 发布载荷（含 `WEA.exe`、ADB、scrcpy 和许可证）放到 `payload/`；把官方编译器的 `license.txt` 复制为 `installer-engine-license.txt` 并放置上述语言文件，再运行 `ISCC.exe WEA-Setup.iss`。输出到 `output/`。不把编译器本体、运行时包或密钥纳入本源码目录。

安装器不自动安装 .NET 8 Desktop Runtime，也不自动启动牛马。默认 D 盘目录在 D 盘不可访问时回退到系统 Program Files，且拒绝初次安装时覆盖非空目录。

不要用裸构建的依赖声明覆盖完整安装载荷的 `third-party-notices/THIRD-PARTY-NOTICES.txt`。确认其中列出的 ADB 与 scrcpy 对应源码归档、最终文件名和 SHA-256 与 Release 一致；保留 `scrcpy/THIRD-PARTY-NOTICES.txt` 及随组件的许可文本。
