import { join, resolve } from "node:path";
import { mkdirSync, renameSync, existsSync, mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { createHash } from "node:crypto";

const root = resolve(import.meta.dir, "..");
process.chdir(root);
const tools = join(root, ".tools"), sdk = join(tools, "dotnet");
const tmp = mkdtempSync(join(tmpdir(), "yige-build-"));
const env = { ...process.env, DOTNET_ROOT: sdk, PATH: sdk + ";" + process.env.PATH,
  NUGET_PACKAGES: join(tools, "packages"), NUGET_HTTP_CACHE_PATH: join(tools, "http"),
  DOTNET_CLI_HOME: join(tools, "home"), DOTNET_CLI_TELEMETRY_OPTOUT: "1",
  DOTNET_GENERATE_ASPNET_CERTIFICATE:"false", DOTNET_NOLOGO:"1", TMP:tmp, TEMP:tmp, YIGE_SMOKE_REPORT:join(tmp,"error.txt") };
function run(...cmd:string[]) {
  const r=Bun.spawnSync(cmd,{env, stdout:"inherit", stderr:"inherit",stdin:"inherit"});
  if(r.exitCode!==0) throw Error(cmd.join(" ")+" 失败");
}
const dotnet=join(sdk,"dotnet.exe");
try {
  if(!existsSync(dotnet)){
    const zip=join(tmp,"sdk.zip");
    run("curl.exe","-fsSL","--retry","3","https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-win-x64.zip","-o",zip);
    const hash=createHash("sha512").update(await Bun.file(zip).arrayBuffer()).digest("hex");
    if(hash!=="0f6f74b00a3a610520f722ae54ef00fdd5039df797eae23f42ed705a0d7d156759ca4aedbf888f5039d60d75e9a547e330e03e3f73a567a06c519fb09237c282")throw Error("SDK 校验失败");
    mkdirSync(sdk,{recursive:true});
    run("tar.exe","-xf",zip,"-C",sdk);
  }
  const task=process.argv[2]??"build";
  const compile=(...args:string[])=>run(dotnet,...args,"--disable-build-servers");
  if(task==="restore")compile("restore","src/Yige");
  else if(task==="build")compile("build","src/Yige","-c","Release");
  else if(task==="smoke"){
    const dest=join(tmp,"app");
    compile("build","src/Yige","-c","Release","-p:YigeSmoke=true","-p:BaseOutputPath="+tmp+"/bin/","-o",dest);
    // 模拟从 Electron 开发工具启动一格，检查该工具的运行模式是否泄漏给下游应用。
    Object.assign(env, { ELECTRON_RUN_AS_NODE: "1" });
    try {run(join(dest,"Yige.exe"));} catch(e){if(existsSync(join(tmp,"error.txt")))console.error(await Bun.file(join(tmp,"error.txt")).text());throw e;}
    if(!existsSync(join(dest,"pass.txt"))){
      const report=Bun.file(env.YIGE_SMOKE_REPORT);
      throw Error(await report.exists()?await report.text():"窗口验收没有完成");
    }
    console.log(await Bun.file(join(dest,"pass.txt")).text());
  } else if(task==="test") {
    compile("build","tests","-c","Release");
    run(dotnet,"tests/bin/Release/net10.0-windows10.0.22621.0/Tests.dll");
  } else if(task==="publish"||task==="msi"){
    const publish=join(root,"out","publish");
    if(existsSync(publish)) renameSync(publish,join(root,"out","publish-"+Date.now()));
    compile("publish","src/Yige","-c","Release","-o",publish);
    if(task==="msi")compile("build","installer/Yige.wixproj","-c","Release","-p:Platform=x64","-o","out/msi");
  } else throw Error("支持 restore、build、test、smoke、publish、msi");
} finally {
  rmSync(tmp,{force:true,recursive:true,maxRetries:4});
}
