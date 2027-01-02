import SwiftUI

struct VodSharePanel: View {
    let output: OnlineOutput
    let sources: [OnlineSource]
    let close: () -> Void
    @State private var excluded = Set<UUID>()

    private var share: VodShare { output.share }
    private var included: [OnlineSource] { sources.filter { !excluded.contains($0.id) } }

    var body: some View {
        PagePanel("在电视上选片", close: close) {
            if share.enabled {
                Label(share.status, systemImage: share.online ? "checkmark.circle.fill" : "tv")
                    .font(.headline).foregroundStyle(share.online ? Color.sea : Color.white)
                Text("在电视的「在线影视」中打开相同订阅，首次选择「用 Mac 读取」。保持这台 Mac 开机并运行 MiTVCast。")
                    .foregroundStyle(Color.soft).lineSpacing(4)
                Text("重新选择电视或订阅前，请先停用。已在播放的视频不受影响。")
                    .foregroundStyle(Color.soft).lineSpacing(4)
                Button("停用电视选片") { share.stop() }.buttonStyle(KeyButton(compact: true))
            } else if !output.enabled {
                Text("请在本机设置中开启局域网互联。")
            } else {
                Text("Mac 为电视读取以下订阅的目录和分集。电视须已保存相同地址，视频仍由电视直接播放。")
                    .foregroundStyle(Color.soft).lineSpacing(4)
                ForEach(sources) { source in
                    Toggle(isOn: Binding(get: { !excluded.contains(source.id) }, set: { value in
                        if value { excluded.remove(source.id) } else { excluded.insert(source.id) }
                    })) {
                        Text(verbatim: source.name).lineLimit(1).truncationMode(.middle)
                    }.toggleStyle(.checkbox)
                }
                Divider()
                Text("选择一台可信电视后自动重连。名称、目录和播放链接通过局域网明文传输。")
                    .font(.callout).foregroundStyle(Color.soft).lineSpacing(3)
                ForEach(output.targets) { target in
                    Button {
                        guard output.enabled, !included.isEmpty else { return }
                        share.start(target, sources: included)
                    } label: {
                        HStack {
                            Image(systemName: "tv")
                            Text(verbatim: target.name).lineLimit(1)
                            Spacer()
                            Text(verbatim: target.receiver.ip).font(.caption).foregroundStyle(Color.soft)
                        }
                        .padding(12).background(Color.card, in: RoundedRectangle(cornerRadius: 8))
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain).disabled(included.isEmpty)
                }
                if output.targets.isEmpty {
                    Text("未发现电视。请打开 MiTVCast TV 1.22 或更高版本。").foregroundStyle(Color.soft)
                }
                Button(output.searching ? "正在搜索…" : "重新搜索", action: output.refresh)
                    .buttonStyle(KeyButton(compact: true)).disabled(output.searching || output.busy)
            }
        }
    }
}
