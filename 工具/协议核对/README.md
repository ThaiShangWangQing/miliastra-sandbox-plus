# 复核离线消息结构

适用国服 WPF 7.3.0.49816948。只在开发机更新协议表时运行。离线宿主用内嵌表校验，不加载编辑器程序集。

## 重建与校验

在仓库根目录运行以下 PowerShell 命令。请使用从本机安装目录正常部署且校验通过的编辑器。

~~~powershell
$editor = (Resolve-Path '.\编辑器\BeyondEditor.dll').Path
$hostDir = '.\TCP平台\原生路径还原-CSharp'
$out = Join-Path $env:TEMP ('wire-' + [guid]::NewGuid() + '.json')
dotnet run --project '.\工具\协议核对' -c Release -- $editor $out
Compare-Object (Get-Content "$hostDir\EditorWire73.json") (Get-Content $out)
~~~

当前表含 7 个接收命令、1,258 个消息类型、2,124 个需要深入读取的字段。更新编辑器版本时，从新版接收工厂核对命令与类型，更新工具中的版本指纹、输入和输出流类型以及命令表。重新生成并验证后再替换内嵌资源。每一行下标仅在当次生成结果内部有效。

- 工具为每个消息属性、oneof 分支和重复字段分别构造一个非默认值，使用原生 WriteTo 获取字段号，再用原生 MergeFrom 回读。
- 表中非负数指向子消息下标。负数表示打包标量，-1 读取 varint，-4 和 -8 对应固定宽度。字符串、原始字节和未知长度字段仅核对边界，保留原始内容。嵌套上限与当前解码器一致，为 64 层。
- 快照中的 1017.f1.f3.f20.f1.f1.f3.f4.f3.f110.f2 依次经过资源组、文档、图包装、记录、图、节点、引脚、值、包装值和内层值。内层值可为空，单独的零字节会被读作非法标签。
- 校验覆盖传给编辑器的消息结构。它不能判断关卡业务正确性，也不会自动推测缺失值或删除节点。

## 回归测试

以下命令使用 Windows、.NET SDK 和 Python。协议测试启动临时宿主并创建合成关卡，注释测试使用真实编辑器组件和临时注释文件，资源测试使用独立小文件。

~~~powershell
dotnet build "$hostDir\NativeSession.csproj" -c Release
python -B -X utf8 .\测试\test_editor_wire.py "$hostDir\bin\Release\net10.0-windows\NativeSession.exe"
dotnet run --project '.\测试\WpfComments' -c Release -- $editor
python -B -X utf8 .\测试\test_preload.py
~~~
