// Windows Installer 的旧 ICE03 词表不识别 WinUI 的部分本地化语言，
// 且 WinUI 主库中内置的语言列表超过 MSI 旧表建议长度。限定到具体文件和字段。
const [tool, msi, payload] = Bun.argv.slice(2);
const files = await Bun.file(payload).text();
const knownIds = new Set<string>();
for (const [, fileId, path] of files.matchAll(/<File Id="(\w+)" Source="\$\(var\.PublishDir\)\\([^"]+)"/g)) {
  if (/^Microsoft\.UI\.Xaml(\.Phone)?\.dll$/i.test(path)
      || /^(gd-gb|mi-NZ|ug-CN)\\Microsoft\.UI\.Xaml(\.Phone)?\.dll\.mui$/i.test(path)) {
    knownIds.add(fileId);
  }
}

const validation = Bun.spawnSync(["dotnet", tool, "msi", "validate", "-ice", "ICE03", msi]);
const lines = (validation.stdout.toString() + "\n" + validation.stderr.toString())
  .split(/\r?\n/).filter(line => line.trim());
const expected = lines.every(line => {
  const found = line.match(/ICE03: (?:Invalid Language Id|String overflow \(greater than length permitted in column\)); Table: File, Column: Language, Key\(s\): (\w+)\s*$/);
  return found && knownIds.has(found[1]);
});
if (!expected || (validation.exitCode !== 0 && (validation.exitCode !== 204 || lines.length === 0))) {
  throw new Error(`安装包 ICE03 校验失败（${validation.exitCode}）\n${lines.join("\n")}`);
}
console.log(`ICE03 校验完成，已核对 ${lines.length} 条 WinUI 内置语言表兼容性提示。`);
