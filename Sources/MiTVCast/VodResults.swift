import SwiftUI

struct VodResults: View {
    @Bindable var browser: VodBrowser
    let collection: VodCollection
    @FocusState private var searching: Bool
    private let areas = ["中国大陆", "中国香港", "中国台湾", "美国", "韩国", "日本", "英国", "法国", "德国", "泰国", "印度", "加拿大"]
    private let currentYear = Calendar(identifier: .gregorian).component(.year, from: Date())

    var body: some View {
        VStack(spacing: 12) {
            if browser.tab == .search { search } else { filters }
            if browser.partial {
                Label("部分来源未能加载，已显示其余结果。", systemImage: "exclamationmark.circle")
                    .font(.callout).foregroundStyle(Color.soft)
            }
            ScrollView {
                LazyVGrid(columns: [GridItem(.adaptive(minimum: 126, maximum: 190), spacing: 15, alignment: .top)],
                          spacing: 20) {
                    ForEach(browser.results) { item in
                        VodPoster(item: item, progress: collection.position(item)) { browser.show(item) }
                            .onAppear {
                                if item.id == browser.results.last?.id && browser.tab != .search {
                                    browser.load(reset: false)
                                }
                            }
                    }
                }
                .padding(.horizontal, 32).padding(.top, 6)
                footer.padding(.vertical, 24).frame(maxWidth: .infinity)
            }.id(browser.revision)
        }
    }

    private var search: some View {
        HStack {
            HStack {
                Image(systemName: "magnifyingglass").foregroundStyle(Color.soft)
                TextField("输入片名，搜索已启用的来源", text: $browser.search)
                    .textFieldStyle(.plain).focused($searching).onSubmit { browser.filter() }
                if !browser.search.isEmpty {
                    Button { browser.change(.search); searching = true } label: { InlineIcon(symbol: "xmark.circle.fill") }
                        .buttonStyle(.plain).accessibilityLabel("清除搜索")
                }
            }
            .padding(.horizontal, 12).frame(height: 36).background(Color.card, in: RoundedRectangle(cornerRadius: 8))
            Button("搜索") { browser.filter() }.buttonStyle(KeyButton(primary: true, compact: true))
                .disabled(browser.search.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
        }.padding(.horizontal, 32).onAppear { searching = true }
    }

    private var filters: some View {
        HStack(spacing: 12) {
            Picker("类型", selection: $browser.genre) {
                Text("全部类型").tag("")
                ForEach(browser.genres, id: \.self) { Text($0).tag($0) }
            }
            Picker("地区", selection: $browser.area) {
                Text("全部地区").tag("")
                ForEach(areas, id: \.self) { Text($0).tag($0) }
            }
            Menu {
                Button("全部年份") { browser.year = nil }
                ForEach(0..<10, id: \.self) { offset in yearButton(currentYear - offset) }
                Divider()
                ForEach(Array(stride(from: ((currentYear - 10) / 10) * 10, through: 1890, by: -10)), id: \.self) { decade in
                    Menu(String(decade) + " 年代") {
                        ForEach(Array(stride(from: min(currentYear - 10, decade + 9),
                                              through: max(1895, decade), by: -1)), id: \.self) { year in
                            yearButton(year)
                        }
                    }
                }
            } label: {
                Text(browser.year.map { String($0) + " 年" } ?? "全部年份")
            }.accessibilityLabel("年份")
            Spacer()
            if browser.year == nil {
                Picker("排序", selection: $browser.newest) {
                    Text("年份从新到旧").tag(false)
                    Text("最近更新").tag(true)
                }
            } else {
                Label("按最近更新排列", systemImage: "arrow.down").font(.callout).foregroundStyle(Color.soft)
            }
        }
        .labelsHidden().controlSize(.large).padding(.horizontal, 32)
        .onChange(of: browser.genre) { browser.filter() }
        .onChange(of: browser.area) { browser.filter() }
        .onChange(of: browser.year) { browser.filter() }
        .onChange(of: browser.newest) { browser.filter() }
    }

    private func yearButton(_ year: Int) -> some View {
        Button(String(year)) { browser.year = year }
    }

    @ViewBuilder private var footer: some View {
        if browser.loading {
            ProgressView("正在读取…").controlSize(.small)
        } else if let message = browser.message {
            Text(message).foregroundStyle(Color.soft)
            Button("重试") { browser.load(reset: browser.results.isEmpty) }.buttonStyle(KeyButton(compact: true))
        } else if browser.more {
            Button(browser.results.isEmpty ? "这批没有匹配的影片，继续查找" : "加载更多") {
                browser.load(reset: false)
            }
            .buttonStyle(KeyButton(compact: true))
        } else if browser.results.isEmpty {
            if browser.tab == .search && browser.search.isEmpty {
                ContentUnavailableView("搜索影片", systemImage: "magnifyingglass")
            } else {
                ContentUnavailableView("没有匹配的影片", systemImage: "film")
            }
        }
    }
}
