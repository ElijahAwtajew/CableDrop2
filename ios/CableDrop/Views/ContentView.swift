import SwiftUI

struct ContentView: View {
    @ObservedObject var server: CableDropServer

    @State private var showDocumentPicker = false
    @State private var showPhotoPicker = false
    @State private var showActivityLog = false

    private var unsavedMediaCount: Int {
        server.receivedFiles.filter { $0.isMedia && !$0.savedToPhotos }.count
    }

    var body: some View {
        NavigationStack {
            List {
                connectionSection

                if let progress = server.activeProgress {
                    activeTransferSection(progress)
                }

                sendActionsSection

                if !server.queuedOutgoingItems.isEmpty {
                    outgoingQueueSection
                }

                receivedFilesSection

                activityLogSection
            }
            .listStyle(.insetGrouped)
            .navigationTitle("CableDrop")
            .toolbar {
                ToolbarItem(placement: .topBarTrailing) {
                    Button {
                        server.restartListener()
                    } label: {
                        Image(systemName: "arrow.clockwise")
                    }
                    .accessibilityLabel("Restart USB Listener")
                }
            }
            .sheet(isPresented: $showDocumentPicker) {
                DocumentPicker { urls in
                    server.enqueuePickedDocuments(urls)
                }
            }
            .sheet(isPresented: $showPhotoPicker) {
                PhotoPicker { results in
                    server.enqueuePickedPhotos(results)
                }
            }
            .alert(
                "CableDrop",
                isPresented: Binding(
                    get: { server.alertMessage != nil },
                    set: { if !$0 { server.alertMessage = nil } }
                )
            ) {
                Button("OK", role: .cancel) {
                    server.alertMessage = nil
                }
            } message: {
                Text(server.alertMessage ?? "")
            }
        }
    }

    // MARK: - Sections

    private var connectionSection: some View {
        Section {
            HStack(spacing: 12) {
                Circle()
                    .fill(statusColor)
                    .frame(width: 12, height: 12)

                VStack(alignment: .leading, spacing: 3) {
                    Text(statusTitle)
                        .font(.headline)
                    Text(statusSubtitle)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }

                Spacer()

                Text("USB :\(WireProtocol.usbPort)")
                    .font(.caption2.monospaced())
                    .padding(.horizontal, 8)
                    .padding(.vertical, 4)
                    .background(Color.secondary.opacity(0.15))
                    .clipShape(Capsule())
            }
            .padding(.vertical, 4)

            Toggle("Auto-Resume Queue on Reconnect", isOn: $server.autoResumeOnReconnect)
                .font(.subheadline)
        } header: {
            Text("USB Connection")
        } footer: {
            Text("Keep CableDrop open in the foreground during USB transfers. The screen stays awake automatically while a transfer is active.")
        }
    }

    private func activeTransferSection(_ progress: ActiveTransferProgress) -> some View {
        Section {
            VStack(alignment: .leading, spacing: 10) {
                HStack {
                    Label(
                        progress.direction.rawValue,
                        systemImage: progress.direction == .sending ? "arrow.up.circle.fill" : "arrow.down.circle.fill"
                    )
                    .font(.headline)
                    .foregroundStyle(progress.direction == .sending ? .blue : .green)

                    Spacer()

                    Text("\(progress.currentFileIndex) / \(max(1, progress.totalFileCount))")
                        .font(.caption.monospacedDigit())
                        .foregroundStyle(.secondary)
                }

                Text(progress.currentFileName)
                    .font(.subheadline.weight(.medium))
                    .lineLimit(2)

                VStack(alignment: .leading, spacing: 4) {
                    ProgressView(value: progress.currentFileFraction)
                        .tint(progress.direction == .sending ? .blue : .green)
                    HStack {
                        Text(progress.statusMessage)
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                        Spacer()
                        Text("\(Int((progress.currentFileFraction * 100).rounded()))%")
                            .font(.caption2.monospacedDigit())
                            .foregroundStyle(.secondary)
                    }
                }

                if progress.totalFileCount > 1 {
                    VStack(alignment: .leading, spacing: 4) {
                        ProgressView(value: progress.batchFraction)
                            .tint(.secondary)
                        HStack {
                            Text("Overall: \(TransferFormatters.bytes(progress.batchBytesTransferred)) / \(TransferFormatters.bytes(progress.batchTotalBytes))")
                                .font(.caption2)
                                .foregroundStyle(.secondary)
                            Spacer()
                            Text("\(Int((progress.batchFraction * 100).rounded()))%")
                                .font(.caption2.monospacedDigit())
                                .foregroundStyle(.secondary)
                        }
                    }
                }

                HStack {
                    Label(TransferFormatters.speedMBps(progress.speedBytesPerSec), systemImage: "speedometer")
                        .font(.subheadline.monospacedDigit().weight(.semibold))
                    Spacer()
                    Label("ETA \(TransferFormatters.eta(progress.etaSeconds))", systemImage: "clock")
                        .font(.subheadline.monospacedDigit())
                        .foregroundStyle(.secondary)
                }

                Button(role: .destructive) {
                    server.cancelActiveTransfer()
                } label: {
                    Label("Cancel Transfer", systemImage: "xmark.circle.fill")
                        .frame(maxWidth: .infinity)
                }
                .buttonStyle(.borderedProminent)
                .tint(.red)
            }
            .padding(.vertical, 4)
        } header: {
            Text("Active Transfer")
        }
    }

    private var sendActionsSection: some View {
        Section {
            if server.isPreparingMedia {
                HStack(spacing: 10) {
                    ProgressView()
                    Text("Preparing original files without transcoding...")
                        .font(.subheadline)
                        .foregroundStyle(.secondary)
                }
                .padding(.vertical, 4)
            }

            HStack(spacing: 12) {
                Button {
                    showDocumentPicker = true
                } label: {
                    VStack(spacing: 6) {
                        Image(systemName: "folder.fill")
                            .font(.title2)
                        Text("Files & Folders")
                            .font(.subheadline.weight(.semibold))
                        Text("Direct Stream")
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                    }
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 12)
                }
                .buttonStyle(.bordered)
                .disabled(server.isPreparingMedia)

                Button {
                    showPhotoPicker = true
                } label: {
                    VStack(spacing: 6) {
                        Image(systemName: "photo.on.rectangle.angled")
                            .font(.title2)
                        Text("Photos & Videos")
                            .font(.subheadline.weight(.semibold))
                        Text("HEIC / RAW / ProRes")
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                    }
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 12)
                }
                .buttonStyle(.borderedProminent)
                .disabled(server.isPreparingMedia)
            }
            .listRowInsets(EdgeInsets(top: 8, leading: 12, bottom: 8, trailing: 12))
        } header: {
            Text("Send to Windows PC")
        }
    }

    private var outgoingQueueSection: some View {
        Section {
            HStack {
                let totalSize = server.queuedOutgoingItems.reduce(UInt64(0)) { $0 + $1.fileSize }
                VStack(alignment: .leading, spacing: 2) {
                    Text("\(server.queuedOutgoingItems.count) item(s) waiting")
                        .font(.subheadline.weight(.semibold))
                    Text(TransferFormatters.bytes(totalSize))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                if server.activeProgress == nil {
                    Button("Send Now") {
                        server.startSendingQueue()
                    }
                    .buttonStyle(.borderedProminent)
                    .disabled(!server.connectionState.isConnected)

                    Button("Clear", role: .destructive) {
                        server.clearOutgoingQueue()
                    }
                    .buttonStyle(.bordered)
                }
            }

            ForEach(server.queuedOutgoingItems.prefix(6)) { item in
                HStack {
                    Image(systemName: item.isDirectory ? "folder" : "doc")
                        .foregroundStyle(.secondary)
                    Text(item.relativePath)
                        .font(.caption)
                        .lineLimit(1)
                    Spacer()
                    Text(item.isDirectory ? "Folder" : TransferFormatters.bytes(item.fileSize))
                        .font(.caption2.monospacedDigit())
                        .foregroundStyle(.secondary)
                }
            }
            if server.queuedOutgoingItems.count > 6 {
                Text("and \(server.queuedOutgoingItems.count - 6) more item(s)...")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
        } header: {
            Text("Outgoing Queue")
        }
    }

    private var receivedFilesSection: some View {
        Section {
            if unsavedMediaCount > 1 {
                Button {
                    server.saveAllMediaToPhotos()
                } label: {
                    Label("Save All \(unsavedMediaCount) Photos/Videos to Photo Library", systemImage: "square.and.arrow.down.on.square")
                        .frame(maxWidth: .infinity)
                }
                .buttonStyle(.bordered)
            }

            if server.receivedFiles.isEmpty {
                VStack(alignment: .leading, spacing: 4) {
                    Text("No received files yet")
                        .font(.subheadline)
                        .foregroundStyle(.secondary)
                    Text("Files sent from Windows appear here and in Files > On My iPhone > CableDrop.")
                        .font(.caption)
                        .foregroundStyle(.tertiary)
                }
                .padding(.vertical, 6)
            } else {
                ForEach(server.receivedFiles) { record in
                    HStack(spacing: 10) {
                        Image(systemName: iconName(for: record))
                            .font(.title3)
                            .foregroundStyle(record.isMedia ? .blue : .secondary)
                            .frame(width: 28)

                        VStack(alignment: .leading, spacing: 3) {
                            Text(record.relativePath)
                                .font(.subheadline.weight(.medium))
                                .lineLimit(2)
                            HStack(spacing: 8) {
                                Text(TransferFormatters.bytes(record.fileSize))
                                if record.sha256Hex != nil {
                                    Label("SHA-256", systemImage: "checkmark.shield.fill")
                                        .foregroundStyle(.green)
                                }
                            }
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                        }

                        Spacer()

                        if record.isMedia {
                            if record.savedToPhotos {
                                Image(systemName: "checkmark.circle.fill")
                                    .foregroundStyle(.green)
                                    .accessibilityLabel("Saved to Photos")
                            } else {
                                Button {
                                    server.saveRecordToPhotos(record)
                                } label: {
                                    Image(systemName: "photo.badge.plus")
                                }
                                .buttonStyle(.bordered)
                                .controlSize(.small)
                                .accessibilityLabel("Save to Photo Library")
                            }
                        }

                        ShareLink(item: record.localURL) {
                            Image(systemName: "square.and.arrow.up")
                        }
                        .buttonStyle(.borderless)
                    }
                    .swipeActions(edge: .trailing, allowsFullSwipe: true) {
                        Button(role: .destructive) {
                            server.deleteReceivedFile(record)
                        } label: {
                            Label("Delete", systemImage: "trash")
                        }
                    }
                }
            }
        } header: {
            HStack {
                Text("Received Files")
                Spacer()
                Button("Refresh") {
                    server.refreshReceivedFiles()
                }
                .font(.caption)
            }
        } footer: {
            Text("Saved directly to Files > On My iPhone > CableDrop.")
        }
    }

    private var activityLogSection: some View {
        Section {
            DisclosureGroup("Activity Log (\(server.logs.count))", isExpanded: $showActivityLog) {
                if server.logs.isEmpty {
                    Text("No events recorded.")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                } else {
                    ForEach(server.logs.prefix(40)) { entry in
                        HStack(alignment: .top, spacing: 6) {
                            Text(entry.timestamp, style: .time)
                                .font(.caption2.monospacedDigit())
                                .foregroundStyle(.secondary)
                            Text(entry.message)
                                .font(.caption2)
                                .foregroundStyle(entry.isError ? .red : .primary)
                        }
                    }
                }
            }
        }
    }

    // MARK: - Helpers

    private var statusColor: Color {
        switch server.connectionState {
        case .connected: return .green
        case .listening: return .orange
        case .starting: return .yellow
        case .error: return .red
        }
    }

    private var statusTitle: String {
        switch server.connectionState {
        case .connected(let peerName, _):
            return "Connected to \(peerName)"
        case .listening:
            return "Waiting for Windows PC"
        case .starting:
            return "Starting USB Server..."
        case .error:
            return "USB Server Error"
        }
    }

    private var statusSubtitle: String {
        switch server.connectionState {
        case .connected:
            return "Direct USB TCP link active (usbmuxd)"
        case .listening:
            return "Plug in USB cable and launch CableDrop on Windows"
        case .starting:
            return "Binding 127.0.0.1:\(WireProtocol.usbPort)"
        case .error(let msg):
            return msg
        }
    }

    private func iconName(for record: ReceivedFileRecord) -> String {
        if record.isVideo { return "video.fill" }
        if record.isPhoto { return "photo.fill" }
        return "doc.fill"
    }
}