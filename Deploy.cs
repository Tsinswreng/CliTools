#!/usr/bin/env dotnet
#:package Tsinswreng.CsSh@0.4.0-alpha.2
#:property PublishAot=false
using System.Runtime.CompilerServices;
using Tsinswreng.CsSh;
using static Tsinswreng.CsSh.ShGlobal;
using CT = System.Threading.CancellationToken;
var Ct = new CT();
// 產品入口只負責把產品源碼位置與安裝目錄交給 CliTools；部署實現在 CliTools。
const string Tool = "../DeployTswgCsApp.cs";
const string ProductRoot = "M:/_/Code/Ngan/Ngan.Tts";
var InstallRoot = GetCallerDir();
var Result = await Cmd("dotnet", [
	Tool,
	"--product-root", ProductRoot,
	"--install-root", (string)InstallRoot,
]).Try().Run(Ct);
Environment.ExitCode = Result.ExitCode;

