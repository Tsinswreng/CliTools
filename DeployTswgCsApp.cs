#!/usr/bin/env dotnet
#:package Tsinswreng.CsSh@0.4.0-alpha.2
#:property PublishAot=false

using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Tsinswreng.CsSh;
using static Tsinswreng.CsSh.ShGlobal;
using CT = System.Threading.CancellationToken;

CT Ct = default;
try{
	await Run(args, Ct);
}catch(Exception Ex){
	Console.Error.WriteLine(Ex.Message);
	Environment.ExitCode = 1;
}

/// 建置指定 TswgCsApp 產品，並部署到指定安裝根目錄。
static async Task Run(string[] Args, CT Ct){
	var Opts = ParseArgs(Args);
	var ProductRoot = FullPath(Opts["--product-root"]);
	var InstallRoot = FullPath(Opts["--install-root"]);
	if(!IsDir(ProductRoot)){
		throw new DirectoryNotFoundException($"產品源碼目錄不存在：{ProductRoot}");
	}
	if(!IsDir(InstallRoot)){
		throw new DirectoryNotFoundException($"安裝根目錄不存在：{InstallRoot}");
	}

	var ProductName = BaseName(ProductRoot).ToString();
	var Scripts = ProductRoot/"proj"/$"{ProductName}.Scripts"/$"{ProductName}.Scripts.csproj";
	if(!IsFile(Scripts)){
		throw new FileNotFoundException($"找不到產品維護腳本專案：{Scripts}");
	}
	var ExeName = $"{ProductName}.Windows.exe";

	// 建置前先確認程式已關閉，免得長時間建置後才被執行中的實例擋住。
	EnsureNotRunning(ExeName);

	await Cmd("dotnet", ["run", "--project", Scripts, "--", "StampBuildInfo"]).Run(Ct);
	await Cmd("dotnet", ["run", "--project", Scripts, "--", "Pack", "win"]).Run(Ct);
	var BuildTime = DateTimeOffset.Now;

	var ManifestPath = ProductRoot/"proj"/"manifest.json";
	using var Manifest = JsonDocument.Parse(File.ReadAllText(ManifestPath.ToString()));
	var Product = Manifest.RootElement.GetProperty("Product");
	var CommittedAtRaw = Product.GetProperty("CommittedAt").GetString()
		?? throw new InvalidOperationException($"manifest 缺少 Product.CommittedAt：{ManifestPath}");
	var CommittedAt = DateTimeOffset.Parse(
		CommittedAtRaw,
		CultureInfo.InvariantCulture,
		DateTimeStyles.RoundtripKind
	);
	var Name = $"{Product.GetProperty("VerSeq").GetInt32():0000}-{Product.GetProperty("SemVer").GetString()}";
	var Tar = ProductRoot/"dist"/Name/$"{ProductName}-{Name}-win-x64.tar.gz";
	if(!IsFile(Tar)){
		throw new FileNotFoundException($"找不到本次打包產物：{Tar}");
	}

	var DirName = $"{MkFileTime(CommittedAt)}_{MkFileTime(BuildTime)}";
	var Output = InstallRoot/DirName;
	if(Exists(Output)){
		throw new IOException($"版本目錄已存在：{Output}");
	}

	// 再次確認程式未啟動，並解析目前版本；目前版本可能仍是舊的 publish-* 命名。
	EnsureNotRunning(ExeName);
	var App = InstallRoot/"app";
	var Old = Current(InstallRoot, App);
	if(Old != null && !IsFile(Old/ExeName)){
		throw new IOException($"app 指向的目錄缺少入口程式：{Old}");
	}

	await Mkdir(Output, Ct);
	await Cmd("tar", ["-xzf", Tar, "-C", Output, "--strip-components=1"]).Run(Ct);
	if(!IsFile(Output/ExeName)){
		throw new FileNotFoundException($"產物中缺少入口程式：{ExeName}");
	}

	// 先把舊版本的用戶資料搬到新版本，再切換入口；首次沒有舊版本時建立空 Data。
	if(Old != null){
		CopyData(Old/"Data", Output/"Data");
	}else{
		await Mkdir(Output/"Data", Ct);
		Echo("首次建立 app，不自動選擇歷史目錄；舊版資料需手動遷入 Data。");
	}
	await Switch(App, InstallRoot/"app.next", InstallRoot/"app.previous", Output, Old, Ct);
	Echo($"已部署：{Output}");
	Echo($"代碼時間：{CommittedAtRaw}");
	Echo($"構建時間：{BuildTime:yyyy-MM-dd'T'HH:mm:ss.fffzzz}");
	Echo($"固定入口：{App/ExeName}");
}

/// 只接受 --product-root 與 --install-root 兩個必填選項。
static Dictionary<string, string> ParseArgs(string[] Args){
	var Ans = new Dictionary<string, string>(StringComparer.Ordinal);
	for(var I = 0; I < Args.Length; I++){
		var Key = Args[I];
		if(Key != "--product-root" && Key != "--install-root"){
			throw new ArgumentException($"不認識的參數：{Key}");
		}
		if(I + 1 >= Args.Length || Args[I + 1].StartsWith("--", StringComparison.Ordinal)){
			throw new ArgumentException($"{Key} 後面要接目錄路徑");
		}
		Ans[Key] = Args[++I];
	}
	if(!Ans.ContainsKey("--product-root") || !Ans.ContainsKey("--install-root")){
		throw new ArgumentException("需要 --product-root <產品源碼目錄> 與 --install-root <安裝根目錄>");
	}
	return Ans;
}

/// 依入口 exe 名稱確認目前沒有程式在執行。
static void EnsureNotRunning(string ExeName){
	var ProcessName = Path.GetFileNameWithoutExtension(ExeName);
	if(Process.GetProcessesByName(ProcessName).Length != 0){
		throw new IOException($"請先關閉 {ExeName} 再部署。");
	}
}

/// 讀取目前 app 聯接指向的版本目錄；接受舊的 publish-* 與新的時間戳命名。
static string? Current(Pth Home, Pth App){
	var Info = new DirectoryInfo(App);
	if(Info.LinkTarget == null && !Exists(App)){
		return null;
	}
	var Target = Info.ResolveLinkTarget(false) as DirectoryInfo;
	if(Target == null || !Target.Exists || Target.LinkTarget != null ||
		!string.Equals(Target.Parent?.FullName, new DirectoryInfo(Home).FullName, StringComparison.OrdinalIgnoreCase) ||
		Target.Name.StartsWith("app.", StringComparison.OrdinalIgnoreCase)){
		throw new IOException($"入口未指向本產品的版本目錄：{App}");
	}
	return Target.FullName;
}

/// 用戶資料優先；保留新版新增的預設檔。遇到聯接時停止，避免跨目錄複製。
static void CopyData(Pth Source, Pth Dest){
	var SourceInfo = new DirectoryInfo(Source);
	if(SourceInfo.LinkTarget != null || new DirectoryInfo(Dest).LinkTarget != null){
		throw new IOException($"資料路徑含聯接：{Source} 或 {Dest}");
	}
	if(!SourceInfo.Exists){
		throw new DirectoryNotFoundException($"目前版本缺少資料目錄：{Source}");
	}
	Mkdir(Dest);
	foreach(var Item in SourceInfo.EnumerateFileSystemInfos()){
		var DestPath = Dest/Item.Name;
		if(Item.LinkTarget != null || new FileInfo(DestPath).LinkTarget != null){
			throw new IOException($"不複製連結：{Item.FullName} 或 {DestPath}");
		}
		if(Item is DirectoryInfo){
			CopyData(Item.FullName, DestPath);
		}else{
			File.Copy(Item.FullName, DestPath, true);
		}
	}
}

/// 先建立新聯接，再改名。切換失敗就復原舊聯接，永不遞迴刪除版本目錄。
static async Task Switch(Pth App, Pth Next, Pth Backup, Pth Output, string? Old, CT Ct){
	if(Exists(Backup) || Exists(Next)){
		throw new IOException($"上次切換未完成，請先檢查 {Backup} 和 {Next}");
	}
	await Cmd("cmd.exe", ["/d", "/c", "mklink", "/J", Path.GetFullPath(Next), Path.GetFullPath(Output)]).Run(Ct);
	if(Old != null){
		Directory.Move(App, Backup);
	}
	try{
		Directory.Move(Next, App);
	}catch{
		if(Old != null){
			Directory.Move(Backup, App);
		}
		throw;
	}
	if(Old != null && new DirectoryInfo(Backup).LinkTarget != null){
		Directory.Delete(Backup, false);
	}
}

/// 把時間格式化成 Windows 檔名可用的本地時間；時區偏移不帶冒號。
static string MkFileTime(DateTimeOffset Time){
	return Time.ToString("yyyy-MM-dd'T'HHmmss.fffzzz", CultureInfo.InvariantCulture).Replace(":", "");
}
