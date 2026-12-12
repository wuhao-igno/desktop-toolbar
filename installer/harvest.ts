// 按目录生成稳定的组件标识，确保每用户安装能通过 HKCU 判断组件归属。
import { createHash } from "node:crypto";
import { mkdir, readdir } from "node:fs/promises";
import { dirname, join, resolve } from "node:path";

const [root, output] = Bun.argv.slice(2);
if (!root || !output) throw new Error("需要传入发布目录和组件清单路径");
const directories: string[] = [];
const components: string[] = [];
const id = (path: string) => createHash("sha256").update("Yige/" + path.toLowerCase()).digest("hex").slice(0, 32);
function componentGuid(path: string) {
  const digest = createHash("sha1")
    .update(Buffer.from("2a9e9e9af6204591a025711c1cf78ae0", "hex"))
    .update(path.toLowerCase()).digest();
  digest[6] = (digest[6] & 0x0f) | 0x50;
  digest[8] = (digest[8] & 0x3f) | 0x80;
  return digest.subarray(0, 16).toString("hex")
    .replace(/^(\w{8})(\w{4})(\w{4})(\w{4})(\w{12})$/, "$1-$2-$3-$4-$5");
}
const xml = (text: string) => text.replaceAll("&", "&amp;").replaceAll('"', "&quot;").replaceAll("<", "&lt;");

async function collect(relative: string, directory: string): Promise<void> {
  const items = await readdir(resolve(root, relative), { withFileTypes: true });
  const rows: string[] = [];
  for (const item of items.sort((a, b) => a.name.localeCompare(b.name, "en"))) {
    const path = join(relative, item.name);
    if (item.isDirectory()) {
      const child = "D" + id(path);
      directories.push(`<DirectoryRef Id="${directory}"><Directory Id="${child}" Name="${xml(item.name)}" /></DirectoryRef>`);
      await collect(path, child);
    } else if (item.isFile()) {
      if (/\.pdb$/i.test(item.name)) continue;
      const file = path === "Yige.exe" ? "YigeExe" : "F" + id(path);
      rows.push(`<File Id="${file}" Source="$(var.PublishDir)\\${xml(path)}" />`);
    } else {
      throw new Error("发布目录含意外的链接或设备文件 " + path);
    }
  }
  const key = "C" + id(relative);
  components.push(`<Component Id="${key}" Guid="${componentGuid(relative)}" Directory="${directory}">
    <RegistryValue Root="HKCU" Key="Software\\Yige\\Installer" Name="${key}" Type="integer" Value="1" KeyPath="yes" />
    <RemoveFolder Id="R${key}" On="uninstall" />
    ${rows.join("\n    ")}
  </Component>`);
}

await collect("", "INSTALLFOLDER");
await mkdir(dirname(output), { recursive: true });
await Bun.write(output, `<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">
  <Fragment>
    ${directories.join("\n    ")}
    <ComponentGroup Id="YigePayload">
      ${components.join("\n      ")}
    </ComponentGroup>
  </Fragment>
</Wix>\n`);
