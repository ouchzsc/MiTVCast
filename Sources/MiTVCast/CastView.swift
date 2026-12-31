import SwiftUI
import CastCore

struct CastView: View {
    let model: CastController
    @State private var showHelp = false

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 10) {
                Image(nsImage: NSApp.applicationIconImage)
                    .resizable().frame(width: 46, height: 46).padding(.leading, -5)
                Text("MiTVCast").font(.system(size: 23, weight: .bold, design: .rounded))
                Spacer()
                Button { showHelp.toggle() } label: {
                    Label("投屏帮助", systemImage: "questionmark.circle")
                        .font(.system(size: 13, weight: .medium))
                        .foregroundStyle(Color.soft)
                }
                .buttonStyle(.plain)
                .popover(isPresented: $showHelp, arrowEdge: .bottom) { HelpView() }
            }
            .padding(.bottom, 20)
            HStack(spacing: 18) {
                MovieView(model: model)
                TelevisionList(model: model)
                    .frame(width: 276)
            }
            .frame(maxHeight: .infinity)
            if let message = model.warning {
                HStack(spacing: 8) {
                    Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.orange)
                    Text(message).font(.callout).lineLimit(2).fixedSize(horizontal: false, vertical: true)
                    Spacer()
                    Button { model.warning = nil } label: { InlineIcon(symbol: "xmark") }
                        .buttonStyle(.plain).accessibilityLabel("关闭提示")
                }
                .padding(.leading, 12).padding(.trailing, 6).padding(.vertical, 4)
                .background(.orange.opacity(0.10), in: RoundedRectangle(cornerRadius: 10))
                .padding(.top, 12)
            }
            PlayerBar(model: model).padding(.top, 22)
        }
        .padding(.horizontal, 28)
        .padding(.top, 12)
        .padding(.bottom, 26)
        .frame(minWidth: 750, minHeight: 494)
        .background(Color.base.ignoresSafeArea())
        .foregroundStyle(.white)
        .tint(Color.sea)
    }
}

private struct MovieView: View {
    let model: CastController
    @State private var target = false

    var body: some View {
        ZStack {
            if model.movie == nil {
                VStack(spacing: 0) {
                    StageArtwork().padding(.bottom, 14)
                    Text("拖入本地视频").font(.system(size: 20, weight: .semibold))
                    Text("支持 MP4、MOV、MKV 等格式")
                        .font(.system(size: 13)).foregroundStyle(Color.soft).padding(.top, 8)
                    Button { model.chooseMovie() } label: {
                        Label("选择视频", systemImage: "folder")
                    }
                    .buttonStyle(KeyButton(compact: true))
                    .padding(.top, 21)
                }
            } else {
                ZStack {
                    if let poster = model.poster {
                        GeometryReader { frame in
                            Image(nsImage: poster).resizable().scaledToFit()
                                .frame(width: frame.size.width, height: frame.size.height)
                        }
                        .background(.black.opacity(0.65))
                    } else {
                        Image(systemName: "film").font(.system(size: 62, weight: .thin)).foregroundStyle(Color.sea)
                    }
                    if !model.active {
                        VStack {
                            HStack(spacing: 8) {
                                Spacer()
                                Button("更换视频") { model.chooseMovie() }
                                    .font(.system(size: 12, weight: .medium)).padding(.horizontal, 12).frame(height: 30)
                                    .background(.black.opacity(0.65), in: Capsule())
                                Button { model.clearMovie() } label: {
                                    InlineIcon(symbol: "xmark", color: .white).background(.black.opacity(0.65), in: Circle())
                                }.help("移除视频")
                            }.buttonStyle(.plain)
                            Spacer()
                        }.padding(12)
                    } else {
                        VStack {
                            HStack {
                                Label(model.summary, systemImage: model.paused ? "pause.fill" : "airplayvideo")
                                    .font(.system(size: 12, weight: .semibold))
                                    .foregroundStyle(Color.sea)
                                    .padding(.horizontal, 12).frame(height: 30)
                                    .background(.black.opacity(0.75), in: Capsule())
                                Spacer()
                            }
                            Spacer()
                        }.padding(14)
                    }
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background {
            RadialGradient(colors: [Color.sea.opacity(target ? 0.24 : 0.085), .clear],
                           center: UnitPoint(x: 0.5, y: 0.33), startRadius: 0, endRadius: 205)
                .background(Color.card)
        }
        .clipShape(RoundedRectangle(cornerRadius: 20))
        .overlay(RoundedRectangle(cornerRadius: 20)
            .strokeBorder(target ? Color.sea : Color.white.opacity(model.movie == nil ? 0.22 : 0.09),
                          style: StrokeStyle(lineWidth: target ? 2 : 1, dash: model.movie == nil ? [6, 6] : [])))
        .dropDestination(for: URL.self) { files, _ in
            guard !model.active, let first = files.first else { return false }
            if files.count > 1 { model.warning = "每次请选择一个视频文件。"; return false }
            model.load(first)
            return true
        } isTargeted: { target = $0 && !model.active }
    }
}

private struct TelevisionList: View {
    @Bindable var model: CastController

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(spacing: 8) {
                Text("附近的电视").font(.system(size: 16, weight: .semibold))
                Spacer()
                if model.searching {
                    ProgressView().controlSize(.small).frame(width: 28, height: 28)
                } else {
                    Button { Task { await model.refresh() } } label: {
                        InlineIcon(symbol: "arrow.clockwise")
                    }
                    .buttonStyle(.plain).disabled(model.active)
                    .help("重新搜索电视  ⌘R").accessibilityLabel("重新搜索电视")
                }
            }
            if model.televisions.isEmpty {
                Spacer()
                VStack(spacing: 12) {
                    Image(systemName: model.searching ? "dot.radiowaves.left.and.right" : "tv")
                        .font(.system(size: 32, weight: .light)).foregroundStyle(Color.soft)
                    Text(model.searching ? "正在搜索电视…" : "未发现电视")
                        .font(.system(size: 14, weight: .semibold))
                    Text(model.searchHint ?? "请确认电视已开机，并且和这台 Mac 在同一局域网内。")
                        .font(.system(size: 12)).foregroundStyle(Color.soft)
                        .multilineTextAlignment(.center).lineSpacing(3)
                        .fixedSize(horizontal: false, vertical: true)
                }.padding(.horizontal, 10).frame(maxWidth: .infinity)
                Spacer()
            } else {
                ScrollView {
                    VStack(spacing: 7) {
                        ForEach(model.televisions) { tv in
                            row(tv)
                        }
                    }
                }
                .scrollBounceBehavior(.basedOnSize)
                .frame(minHeight: 73)
                if let hint = model.searchHint {
                    Text(hint).font(.caption).lineLimit(2).foregroundStyle(.orange)
                }
                if let tv = model.television, let selected = model.selected {
                    if let audio = model.audio {
                        VStack(alignment: .leading, spacing: 5) {
                            Toggle("音频兼容", isOn: $model.compatibleAudio)
                                .toggleStyle(.switch).controlSize(.small)
                                .font(.system(size: 13, weight: .medium))
                                .disabled(model.active || !model.canEncode)
                            Text(model.compatibleAudio ? "\(audio.codec) → AAC 双声道 · 实时" : "\(audio.codec) · 原片直传")
                                .font(.system(size: 12)).foregroundStyle(Color.soft)
                        }
                        .help(model.canEncode ? "实时转换第一条音轨，保留画面，不生成整片副本" : "需安装 FFmpeg 7 或更高版本才能开启音频兼容")
                    }
                    VStack(alignment: .leading, spacing: 9) {
                        Text("接收服务").font(.system(size: 12, weight: .medium)).foregroundStyle(Color.soft)
                        Menu {
                            ForEach(tv.services) { service in
                                Button { model.select(service) } label: {
                                    if selected == service {
                                        Label(displayName(service), systemImage: "checkmark")
                                    } else {
                                        Text(displayName(service))
                                    }
                                }
                            }
                        } label: {
                            Label(displayName(selected), systemImage: "dot.radiowaves.left.and.right")
                        }
                        .menuStyle(.borderlessButton).menuIndicator(.visible)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .padding(.horizontal, 11).frame(height: 38)
                        .background(.white.opacity(0.055), in: RoundedRectangle(cornerRadius: 10))
                        .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(Color.edge))
                        .disabled(model.active)
                    }
                }
            }
        }
        .padding(19)
        .background(Color.card, in: RoundedRectangle(cornerRadius: 20))
        .overlay(RoundedRectangle(cornerRadius: 20).strokeBorder(Color.edge))
    }

    private func displayName(_ renderer: Renderer) -> String {
        renderer.model.lowercased() == "hyperdlna" ? "小米原生 DLNA" : renderer.name
    }

    private func row(_ tv: Television) -> some View {
        let checked = model.selected?.ip == tv.id
        return Button {
            if !checked { model.select(tv.primary) }
        } label: {
            HStack(spacing: 11) {
                Image(systemName: "tv")
                    .font(.system(size: 21, weight: .medium))
                    .foregroundStyle(checked ? Color.sea : Color.soft)
                VStack(alignment: .leading, spacing: 5) {
                    Text(tv.primary.name).font(.system(size: 14, weight: .medium)).lineLimit(1).truncationMode(.middle)
                    Text(tv.id).font(.system(size: 12, design: .monospaced)).foregroundStyle(Color.soft)
                }
                Spacer(minLength: 0)
                Image(systemName: checked ? "checkmark.circle.fill" : "circle")
                    .font(.system(size: 17)).foregroundStyle(checked ? Color.sea : .soft)
            }
            .padding(.horizontal, 13).frame(height: 72)
            .background(checked ? Color.sea.opacity(0.075) : Color.white.opacity(0.035), in: RoundedRectangle(cornerRadius: 12))
            .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(checked ? Color.sea.opacity(0.55) : Color.edge))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain).disabled(model.active)
        .help(tv.primary.name + " · " + tv.id)
    }
}

private struct PlayerBar: View {
    let model: CastController
    @State private var dragging: Double?

    var body: some View {
        HStack(spacing: 16) {
            if model.active {
                Button {
                    Task { await model.perform(.toggle) }
                } label: {
                    Image(systemName: model.paused ? "play.fill" : "pause.fill")
                        .font(.system(size: 16)).foregroundStyle(Color.ink)
                        .frame(width: 42, height: 42).background(Color.sea, in: Circle())
                }
                .buttonStyle(.plain).help(model.paused ? "继续播放" : "暂停播放")
                .keyboardShortcut(.space, modifiers: []).disabled(!model.playing || model.busy)
                VStack(spacing: 4) {
                    HStack {
                        Text(model.movie?.lastPathComponent ?? "视频").font(.headline).lineLimit(1).truncationMode(.middle)
                        Spacer()
                        Text("\(model.estimatedTime && dragging == nil ? "约 " : "")\(CastController.clock(Int(dragging ?? Double(model.elapsed)))) / \(model.duration > 0 ? CastController.clock(model.duration) : "--:--")")
                            .font(.system(size: 12).monospacedDigit()).foregroundStyle(Color.soft)
                    }
                    Slider(value: Binding(get: { dragging ?? Double(min(model.elapsed, model.duration)) },
                                          set: { dragging = $0 }),
                           in: 0...Double(max(1, model.duration)), step: 1) { editing in
                        if !editing, let seconds = dragging {
                            dragging = nil
                            Task { await model.perform(.seek(Int(seconds))) }
                        }
                    }.controlSize(.small).disabled(model.busy || !model.playing || model.duration == 0)
                        .accessibilityLabel("播放进度")
                }
                Button { Task { await model.perform(.stop) } } label: {
                    Label("停止投屏", systemImage: "stop.fill")
                }.buttonStyle(KeyButton()).disabled(model.busy)
            } else {
                Image(systemName: model.movie == nil ? "lock.shield" : "film")
                    .font(.system(size: 22, weight: .regular))
                    .foregroundStyle(model.movie == nil ? Color.soft : Color.sea)
                VStack(alignment: .leading, spacing: 5) {
                    Text(model.movie?.lastPathComponent ?? "局域网直传")
                        .font(.system(size: 14, weight: .semibold)).lineLimit(1).truncationMode(.middle)
                    Text(model.movie == nil ? "仅所选电视可读取视频，无需上传云端" :
                            [model.note, model.metadata].compactMap { $0 }.joined(separator: "   ·   "))
                        .font(.system(size: 12)).foregroundStyle(Color.soft).lineLimit(1)
                }
                Spacer(minLength: 2)
                Button { Task { await model.cast() } } label: {
                    Label("开始投屏", systemImage: "airplayvideo").frame(minWidth: 100)
                }
                .buttonStyle(KeyButton(primary: true)).keyboardShortcut(.return, modifiers: [])
                .disabled(!model.canCast)
            }
        }.frame(height: 48)
    }
}

private struct HelpView: View {
    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("投屏帮助").font(.headline)
            tip("找不到电视", "保持电视开机并开启 DLNA 投屏，让 Mac 和电视接入同一局域网。请在系统设置的「隐私与安全性 → 本地网络」中允许 MiTVCast 访问，然后按 ⌘R。")
            tip("无法播放", "如果防火墙询问，请允许 MiTVCast 接收入站连接。也可以切换接收服务，或关闭音频兼容后重试。")
            tip("声音断续", "开启「音频兼容」可实时将第一条音轨转为 AAC 双声道。画面不重新编码，独立字幕和其他音轨不会随流发送。拖动进度会从附近的关键帧重新播放。")
            tip("播放中", "保持应用运行和 Mac 联网。空格键暂停或继续，部分接收服务不支持跳转。停止投屏会关闭本地视频服务。")
        }.padding(20).frame(width: 326)
    }

    private func tip(_ title: String, _ info: String) -> some View {
        VStack(alignment: .leading, spacing: 5) {
            Text(title).font(.subheadline.bold())
            Text(info).font(.callout).foregroundStyle(.secondary).lineSpacing(3).fixedSize(horizontal: false, vertical: true)
        }
    }
}
