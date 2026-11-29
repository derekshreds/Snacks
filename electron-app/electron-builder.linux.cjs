// Linux packaging for ONE architecture (SNACKS_LINUX_ARCH = x64 | arm64), used by build-linux.sh.
//
// It is package.json's "build" config with two changes:
//   - the backend and ffmpeg extraResources come from stage/linux-<arch>/{backend,ffmpeg}, which build-linux.sh
//     fills with the linux-<arch> .NET publish and the Linux FFmpeg, so the macOS/Windows staging in backend/ and
//     ffmpeg/ is never touched (the other extraResources, such as THIRD-PARTY-NOTICES.txt, are kept);
//   - every Linux target is built for that one architecture (the backend and FFmpeg differ per arch).
//
// electron-builder writes latest-linux.yml for x64 and latest-linux-arm64.yml for arm64, so the two runs
// never overwrite each other's update metadata.

const base = require("./package.json").build;

const arch = process.env.SNACKS_LINUX_ARCH;
if (arch !== "x64" && arch !== "arm64") {
    throw new Error("SNACKS_LINUX_ARCH must be x64 or arm64");
}

module.exports = {
    ...base,
    extraResources: [
        { from: `stage/linux-${arch}/backend`, to: "backend", filter: ["**/*"] },
        { from: `stage/linux-${arch}/ffmpeg`,  to: "ffmpeg",  filter: ["**/*"] },
        ...base.extraResources.filter((r) => r.from !== "backend" && r.from !== "ffmpeg"),
    ],
    linux: {
        ...base.linux,
        target: base.linux.target.map((t) => ({ ...t, arch: [arch] })),
    },
};
