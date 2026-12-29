//version="2026_1019_105609"
// 改寫為 .NET 10 file-based app：#r 換成 #:package、dotnet-script 的 Args 換成 args。
// 腳本用不到 AOT 發布，關掉以免 restore 拉 ILCompiler 報 NU1903 漏洞警告。
//
// 用法：dotnet SyncSkills.cs [-r] [skill-name]
//   不帶 -r：只輸出失敗（哪個 skill、哪一步、什麼原因），成功完全靜默。
//   帶 -r：原始輸出模式。git 的輸出直接寫終端、不捕獲不過濾，保留舊腳本那套
//          [pull]/[clone]/[sync]/[warn] 進度行，結尾只打 [done]。
#:package Tsinswreng.CsSh@0.4.0-alpha.2
#:property PublishAot=false
//#nullable enable
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using Tsinswreng.CsSh;
using static Tsinswreng.CsSh.ShGlobal;
using CT = System.Threading.CancellationToken;

var CtSource = new CancellationTokenSource();
var Ct = CtSource.Token;
var ScriptDir = GetCallerDir();
var SkillsRepoDir = ScriptDir/".Tsinswreng/Skills";
var AgentsSkillsDir = ScriptDir/".agents/skills";
Pth GithubBaseUrl = "https://github.com/Tsinswreng";

// 參數解析：-r 是原始輸出開關，其餘位置參數是 skill 名；未知的 -xxx 直接報錯，
// 免得拼錯的旗標被當成 skill 名去 clone 一個不存在的倉庫。
var RawMode = args.Contains("-r");
var Positional = args.Where(Arg => Arg != "-r").ToList();
var UnknownOption = Positional.FirstOrDefault(Arg => Arg.StartsWith("-"));
if(UnknownOption is not null){
	Echo($"[error] unknown option: {UnknownOption}");
	Echo("usage: dotnet SyncSkills.cs [-r] [skill-name]");
	return 2;
}

// 只收集失敗，成功的一律不輸出：git 的「Already up to date.」之類全都吞進管線，
// 免得真正的失敗被淹沒。並行同步時各 skill 把失敗寫進同一個集合，跑完統一彙報。
var Failures = new ConcurrentBag<SkillFailure>();

// 命令輸出的非空行（去掉 CRLF 的 \r）；stderr 在前、stdout 在後。
IReadOnlyList<string> NonEmptyLines(ResCmdText Res){
	List<string> Lines = [];
	string[] Texts = [Res.Stderr, Res.Stdout];
	foreach(var Text in Texts){
		foreach(var Raw in Text.Split('\n')){
			var Line = Raw.Trim();
			if(Line.Length > 0){
				Lines.Add(Line);
			}
		}
	}
	return Lines;
}

// 清單合併成單行，最多列 6 條，其餘以 (+N) 帶過，避免一次衝突刷一屏。
string JoinPreview(IReadOnlyList<string> Items){
	var Head = string.Join(", ", Items.Take(6));
	if(Items.Count > 6){
		return $"{Head} (+{Items.Count-6})";
	}
	return Head;
}

// 從 git 輸出挑最能說明失敗的內容：衝突取 CONFLICT 行，其次是 fatal/error 行，
// 都沒有時退回第一條非空行、再退回退出碼。
// 只看第一行是不行的：衝突時第一行往往是「Auto-merging xxx」，看起來像成功。
string GitReason(ResCmdText Res){
	var Lines = NonEmptyLines(Res);
	var Conflicts = Lines.Where(Line => Line.Contains("CONFLICT")).ToList();
	if(Conflicts.Count > 0){
		return JoinPreview(Conflicts);
	}
	var Err = Lines.FirstOrDefault(Line => Line.StartsWith("fatal:") || Line.StartsWith("error:"));
	if(Err is not null){
		return Err;
	}
	if(Lines.Count > 0){
		return Lines[0];
	}
	return $"exit code {Res.Exit.ExitCode}";
}

// pull 失敗後檢查工作樹是否被留在未合併狀態（衝突）。
// 有未合併檔案就代表樹裡帶著 <<<<<<< 之類的衝突標記，這種內容絕不能複製進
// .agents/skills；查詢失敗時回空清單，等同「沒偵測到衝突」。
async Task<IReadOnlyList<string>> UnmergedFiles(Pth RepoDir, CT Ct){
	var Res = await Cmd("git", ["-C", RepoDir, "diff", "--name-only", "--diff-filter=U"], new(Ct: Ct, ThrowOnNonZeroExit: false)).Text(Ct);
	if(Res.Exit.IsNonZeroExit){
		return [];
	}
	return NonEmptyLines(Res);
}

// 執行 git：-r 時不捕獲，子進程直接把輸出寫到終端（等同手動跑）；
// 正常模式捕獲整份輸出，只在失敗時拿來彙報。
async Task<ResCmdText> RunGit(IReadOnlyList<string> GitArgs, CT Ct){
	if(RawMode){
		var Exit = await Cmd("git", GitArgs, new(Ct: Ct, ThrowOnNonZeroExit: false)).Run(Ct);
		return new("", "", Exit);
	}
	return await Cmd("git", GitArgs, new(Ct: Ct, ThrowOnNonZeroExit: false)).Text(Ct);
}

// 失敗的統一出口：-r 時照舊打一行 warn（原始輸出模式下訊息已經直接進終端了），
// 正常模式則記進清單，等跑完一起彙報。
void Fail(string SkillName, string Step, string RawMessage, string Detail){
	if(RawMode){
		Echo(RawMessage);
	}else{
		Failures.Add(new(SkillName, Step, Detail));
	}
}

// skill short name (no prefix), e.g. "csharp-code-doc"
// One skill, end to end: pull the repo if it was cloned before (has .git),
// otherwise clone it, then copy the skill content into .agents/skills/.
// A leftover empty directory counts as "not cloned yet": git clone accepts
// an existing empty target directory, so empty dirs simply get filled in.
// Failures never throw here: they are recorded so one broken repo cannot abort
// the other skills in parallel all-skills mode, and so the run can end with a
// failure-only report. A pull that leaves merge conflicts counts as a failure
// and its tree is not copied, so conflict markers never reach the skills.
async Task SyncOneSkill(string SkillName, CT Ct){
	var RepoName = "tsinswreng-"+SkillName;
	var RepoDir = SkillsRepoDir/RepoName;
	var RepoUrl = GithubBaseUrl/$"skill-{SkillName}.git";
	try{
		if( Exists(RepoDir/".git") ){
			// Repo already cloned: fast-forward it.
			if(RawMode){
				Echo("[pull] "+RepoName);
			}
			var Pull = await RunGit(["-C", RepoDir, "pull"], Ct);
			if(Pull.Exit.IsNonZeroExit){
				// 衝突會把工作樹留在未合併狀態；直接判這個 skill 失敗並跳過複製，
				// 否則衝突標記會被當成 skill 內容複製進 .agents/skills。
				var Unmerged = await UnmergedFiles(RepoDir, Ct);
				if(Unmerged.Count > 0){
					Fail(
						SkillName, "conflict",
						$"[warn] pull conflicted for {RepoName}, copy skipped ({Unmerged.Count} unmerged files): {JoinPreview(Unmerged)}",
						$"pull conflicted; repo left mid-merge, copy skipped ({Unmerged.Count} unmerged files): {JoinPreview(Unmerged)}"
					);
					return;
				}
				// 其他拉取失敗（無 upstream、本地改動擋住等）仍照舊用本地內容同步，
				// 但要在報告裡講清楚同步的不是遠端最新版。
				Fail(
					SkillName, "pull",
					$"[warn] pull failed for {RepoName}, continuing...",
					$"git pull failed; synced the local checkout as-is: {GitReason(Pull)}"
				);
			}
		}else{
			// Never cloned, or only an empty leftover directory: clone into it.
			if(RawMode){
				Echo("[clone] "+RepoName);
			}
			var Clone = await RunGit(["clone", RepoUrl, RepoDir], Ct);
			if(Clone.Exit.IsNonZeroExit){
				Fail(
					SkillName, "clone",
					$"[warn] clone failed for {RepoUrl}, continuing...",
					$"{RepoUrl}: {GitReason(Clone)}"
				);
			}
		}
		// Copy skill content to .agents/skills/
		var Src = RepoDir/RepoName;
		var Dst = AgentsSkillsDir/RepoName;
		if( IsDir(Src) ){
			await Mkdir(AgentsSkillsDir, Ct);
			if(RawMode){
				Echo($"[sync] {Src} -> {Dst}");
			}
			await Rm(Dst, Ct);
			await Cp(Src, Dst, Ct);
		}else{
			Fail(
				SkillName, "copy",
				$"[warn] skill inner directory not found: {Src}, skipping copy",
				$"skill inner directory not found: {Src}"
			);
		}
	}catch(Exception Ex){
		// 檔案操作之類的例外原本會讓 Task.WhenAll 整體失敗、連報告都打不出來；
		// 這裡統一收斂成該 skill 的一條失敗。
		Fail(SkillName, "exception", $"[warn] {SkillName}: {Ex.Message}", Ex.Message);
	}
}

await Mkdir(SkillsRepoDir, Ct);
// 指定參數時只同步該 skill，否則同步 .Tsinswreng/Skills/ 下所有 tsinswreng-* 目錄
// （包含從未 clone 過的空目錄，SyncOneSkill 會把它們 clone 下來）。
IReadOnlyList<string> SkillNames;
if(Positional.Count >= 1){
	SkillNames = [Positional[0]];
}else{
	SkillNames = LsDir(SkillsRepoDir)
		.Select(d => BaseName(d).ToString())
		.Where(Name => Name.StartsWith("tsinswreng-"))
		.Select(Name => Name["tsinswreng-".Length..])
		.ToList();
}

if(SkillNames.Count == 0){
	Echo($"[warn] no skill directories found in {SkillsRepoDir}");
}else{
	await Task.WhenAll(SkillNames.Select(Name => SyncOneSkill(Name, Ct)));
}

// 原始輸出模式不做彙報：git 的輸出已經原樣進終端了，這裡只補一句結束。
if(RawMode){
	Echo("[done]");
}else if(Failures.Count == 0){
	// 一個 skill 都沒找到時上面已經報過了，不必再說「全部成功」。
	if(SkillNames.Count > 0){
		Echo($"[ok] {SkillNames.Count} skills synced, no failures");
	}
}else{
	// 彙報：每個失敗的 skill 只出現一次，下面列出它的失敗步驟與原因；成功的完全不出現。
	foreach(var Group in Failures.GroupBy(F => F.Skill).OrderBy(G => G.Key, StringComparer.Ordinal)){
		Echo($"[fail] {Group.Key}");
		foreach(var Failure in Group){
			Echo($"       {Failure.Step}: {Failure.Detail}");
		}
	}
	Echo($"[summary] {SkillNames.Count} skills, {Failures.Select(F => F.Skill).Distinct().Count()} failed");
}
return 0;

/// 一條失敗記錄：哪個 skill、哪個步驟（pull/clone/conflict/copy/exception）、原因。
record SkillFailure(string Skill, string Step, string Detail);
