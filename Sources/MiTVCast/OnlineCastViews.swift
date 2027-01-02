import CastCore
import SwiftUI

struct OnlineOutput {
    let cast: OnlineCasting
    let share: VodShare
    let enabled: Bool
    let busy: Bool
    let targets: [OnlineTarget]
    let searching: Bool
    let refresh: () -> Void

    var notice: String? {
        if !enabled { return "请先在本机设置中开启局域网互联。" }
        if busy { return "请先结束这台 Mac 上的片库投屏，再投放在线节目。" }
        if targets.isEmpty { return "暂未发现电视。请在同一局域网的电视上打开 MiTVCast TV 1.21 或更高版本。" }
        return nil
    }
}

struct OnlineCastPicker: View {
    let choice: OnlineSelection
    let output: OnlineOutput
    let send: (OnlineTarget) -> Void
    let close: () -> Void

    var body: some View {
        PagePanel("选择播放电视", close: close) {
            Text(verbatim: choice.title)
                .font(.system(size: 17, weight: .semibold)).lineLimit(2).truncationMode(.middle)
            if let notice = output.notice {
                Text(verbatim: notice).foregroundStyle(Color.soft).lineSpacing(4)
            } else {
                Text("仅向所选电视发送这个节目的名称和播放地址。电视会自行联网播放，替换当前内容。请在可信局域网内使用。")
                    .foregroundStyle(Color.soft).lineSpacing(4)
                ForEach(output.targets) { target in
                    Button { send(target) } label: {
                        HStack(spacing: 12) {
                            Image(systemName: "tv").font(.system(size: 20))
                            VStack(alignment: .leading, spacing: 4) {
                                Text(verbatim: target.name).font(.system(size: 15, weight: .semibold))
                                Text(verbatim: target.receiver.ip).font(.caption).foregroundStyle(Color.soft)
                            }.lineLimit(1).truncationMode(.middle)
                            Spacer(minLength: 8)
                            Label("在此播放", systemImage: "play.fill")
                                .font(.system(size: 13, weight: .medium)).fixedSize()
                        }
                        .padding(.horizontal, 14).frame(height: 63)
                        .background(Color.white.opacity(0.075), in: RoundedRectangle(cornerRadius: 9))
                        .contentShape(Rectangle())
                    }.buttonStyle(.plain)
                }
            }
            if output.enabled && !output.busy {
                HStack {
                    Spacer()
                    Button(output.searching ? "正在搜索…" : "重新搜索", action: output.refresh)
                        .buttonStyle(KeyButton(compact: true)).disabled(output.searching)
                }
            }
        }
    }
}

struct OnlineCastBar: View {
    let cast: OnlineCasting

    var body: some View {
        if let playback = cast.pending ?? cast.active {
            VStack(spacing: 6) {
                HStack(spacing: 14) {
                    Image(systemName: "airplayvideo").font(.system(size: 22)).foregroundStyle(Color.sea)
                    VStack(alignment: .leading, spacing: 4) {
                        Text(verbatim: playback.title).font(.system(size: 15, weight: .semibold))
                        Text(verbatim: "\(playback.status) · \(playback.target.name)")
                            .font(.caption).foregroundStyle(Color.soft)
                    }
                    .lineLimit(1).truncationMode(.middle)
                    Spacer(minLength: 8)
                    if cast.pending != nil {
                        Button("取消等待", action: cast.cancelPending)
                    } else {
                        if playback.canToggle {
                            let paused = playback.state == "PAUSED_PLAYBACK"
                            Button { Task { await cast.control(.toggle, id: playback.id) } } label: {
                                Label(paused ? "继续" : "暂停", systemImage: paused ? "play.fill" : "pause.fill")
                            }.disabled(cast.sending)
                        }
                        Button { Task { await cast.control(.stop, id: playback.id) } } label: {
                            Label("停止", systemImage: "stop.fill")
                        }.disabled(cast.sending)
                        Button("断开控制", action: cast.disconnect).help("电视将继续播放")
                    }
                }
                .buttonStyle(KeyButton(compact: true))
                if playback.hasTimeline {
                    OnlineCastProgress(cast: cast, playback: playback)
                        .id(playback.id).disabled(cast.sending || !playback.canSeek)
                }
            }
            .padding(.horizontal, 32).padding(.vertical, 12)
            .background(Color.card)
        }
    }
}

private struct OnlineCastProgress: View {
    let cast: OnlineCasting
    let playback: OnlineCasting.Playback
    @State private var preview: Double?

    private var position: Double { min(preview ?? Double(playback.elapsed), Double(playback.duration)) }

    var body: some View {
        HStack(spacing: 10) {
            Button { Task { await cast.control(.backward, id: playback.id) } } label: {
                InlineIcon(symbol: "gobackward.15", color: .white)
            }.help("后退 15 秒").accessibilityLabel("后退 15 秒")
            Text(CastController.clock(Int(position)))
                .frame(minWidth: playback.duration >= 3600 ? 50 : 34, alignment: .trailing)
            Slider(value: Binding(get: { position }, set: { preview = $0 }),
                   in: 0...Double(playback.duration), step: 1) { editing in
                guard !editing, let seconds = preview else { return }
                preview = nil
                Task { await cast.control(.seek(Int(seconds)), id: playback.id) }
            }
            .controlSize(.small).tint(Color.sea)
            .accessibilityLabel("电视播放进度")
            .accessibilityValue("\(CastController.clock(Int(position))) / \(CastController.clock(playback.duration))")
            Text(CastController.clock(playback.duration))
            Button { Task { await cast.control(.forward, id: playback.id) } } label: {
                InlineIcon(symbol: "goforward.15", color: .white)
            }.help("快进 15 秒").accessibilityLabel("快进 15 秒")
        }
        .buttonStyle(.plain).font(.caption).monospacedDigit().foregroundStyle(Color.soft)
        .onChange(of: playback.canSeek) { if !playback.canSeek { preview = nil } }
    }
}
