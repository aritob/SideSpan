import Foundation
import AVFoundation
import CoreMedia
import VideoToolbox
import AppKit
import CMoonlightBridge

public protocol VideoDisplayProtocol: AnyObject {
    var onStatsUpdated: ((StreamStats) -> Void)? { get set }
    var onConnectionTerminated: ((Int32) -> Void)? { get set }
    func clearDisplayImmediate(reason: String)
    func recoverPipeline(reason: String, removeImage: Bool)
}

/// Pure testable Annex-B parser (supports mixed 3-byte and 4-byte start codes and packs 4-byte BE AVCC/HVCC).
public enum AnnexBParser {
    public static func splitNALUs(_ data: Data) -> [Data] {
        let bytes = [UInt8](data)
        let n = bytes.count
        var ranges: [(Int, Int)] = []
        var i = 0
        var nalStart = -1

        while i < n {
            let is4 = (i + 3 < n && bytes[i] == 0 && bytes[i + 1] == 0 && bytes[i + 2] == 0 && bytes[i + 3] == 1)
            let is3 = (!is4 && i + 2 < n && bytes[i] == 0 && bytes[i + 1] == 0 && bytes[i + 2] == 1)
            if is4 || is3 {
                if nalStart >= 0 && i > nalStart {
                    ranges.append((nalStart, i))
                }
                i += is4 ? 4 : 3
                nalStart = i
            } else {
                i += 1
            }
        }
        if nalStart >= 0 && nalStart < n {
            ranges.append((nalStart, n))
        } else if ranges.isEmpty && n > 0 {
            ranges.append((0, n))
        }

        return ranges.compactMap { s, e in e > s ? Data(bytes[s..<e]) : nil }
    }

    public static func packLengthPrefixedAVCC(_ nalus: [Data]) -> Data {
        let total = nalus.reduce(0) { $0 + 4 + $1.count }
        var out = Data(capacity: total)
        for nalu in nalus {
            var beLen = UInt32(nalu.count).bigEndian
            withUnsafeBytes(of: &beLen) { out.append(contentsOf: $0) }
            out.append(nalu)
        }
        return out
    }
}

/// Hardware-accelerated low-latency VideoToolbox + AVSampleBufferDisplayLayer renderer.
/// Forces `kCMSampleAttachmentKey_DisplayImmediately = kCFBooleanTrue` (zero player buffer latency).
public final class VideoDisplayEngine: VideoDisplayProtocol {
    public static let shared = VideoDisplayEngine()

    public let displayLayer = AVSampleBufferDisplayLayer()

    private let lock = NSLock()
    private var negotiatedFormat: Int32 = 0
    private var isHEVC = false
    private var width = 2560
    private var height = 1600
    private var vpsList: [Data] = []
    private var spsList: [Data] = []
    private var ppsList: [Data] = []
    private var formatDescription: CMVideoFormatDescription?
    private var needsIDR = true
    private var streamActive = false

    private var frameCountWindow = 0
    private var droppedCountWindow = 0
    private var lastStatTimeNs: UInt64 = 0
    private var totalEnqueueUsWindow: Double = 0
    private var totalNetAssembleUsWindow: Double = 0
    private var totalHostLatencyTenthsMsWindow: Double = 0
    private var hostLatencySamplesWindow = 0
    private var failureObserver: NSObjectProtocol?
    private var wakeObserver: NSObjectProtocol?

    public var onStatsUpdated: ((StreamStats) -> Void)?
    public var onConnectionTerminated: ((Int32) -> Void)?
    public var onLogMessage: ((String) -> Void)?

    private init() {
        displayLayer.videoGravity = .resizeAspect
        displayLayer.backgroundColor = NSColor.black.cgColor
        installObservers()
    }

    deinit {
        if let o = failureObserver { NotificationCenter.default.removeObserver(o) }
        if let o = wakeObserver { NSWorkspace.shared.notificationCenter.removeObserver(o) }
    }

    private func installObservers() {
        failureObserver = NotificationCenter.default.addObserver(
            forName: .AVSampleBufferDisplayLayerFailedToDecode,
            object: displayLayer,
            queue: .main
        ) { [weak self] _ in
            self?.recoverPipeline(reason: "decode-notification", removeImage: true)
        }

        wakeObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didWakeNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            self?.recoverPipeline(reason: "system-wake", removeImage: true)
        }
    }

    public func clearDisplayImmediate(reason: String) {
        lock.lock()
        streamActive = false
        needsIDR = true
        formatDescription = nil
        vpsList.removeAll()
        spsList.removeAll()
        ppsList.removeAll()
        lock.unlock()

        DispatchQueue.main.async { [weak self] in
            self?.displayLayer.flushAndRemoveImage()
        }
        _ = reason
    }

    public func recoverPipeline(reason: String, removeImage: Bool) {
        lock.lock()
        guard streamActive else { lock.unlock(); return }
        needsIDR = true
        formatDescription = nil
        vpsList.removeAll()
        spsList.removeAll()
        ppsList.removeAll()
        lock.unlock()

        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            if removeImage { self.displayLayer.flushAndRemoveImage() }
            else { self.displayLayer.flush() }
            LiRequestIdrFrame()
        }
        _ = reason
    }

    public func makeVideoCallbacks() -> DECODER_RENDERER_CALLBACKS {
        var cb = DECODER_RENDERER_CALLBACKS()
        LiInitializeVideoCallbacks(&cb)
        cb.setup = { videoFormat, width, height, _, _, _ in
            VideoDisplayEngine.shared.handleSetup(format: videoFormat, width: width, height: height)
        }
        cb.start = {}
        cb.stop = { VideoDisplayEngine.shared.handleStop() }
        cb.cleanup = { VideoDisplayEngine.shared.clearDisplayImmediate(reason: "cleanup") }
        cb.submitDecodeUnit = { decodeUnit in
            guard let du = decodeUnit else { return DR_OK }
            return VideoDisplayEngine.shared.handleSubmitDecodeUnit(du)
        }
        cb.capabilities = CAPABILITY_DIRECT_SUBMIT
        return cb
    }

    public func makeConnectionCallbacks() -> CONNECTION_LISTENER_CALLBACKS {
        var cl = CONNECTION_LISTENER_CALLBACKS()
        LiInitializeConnectionCallbacks(&cl)
        cl.stageStarting = { stage in
            let name = LiGetStageName(stage).map { String(cString: $0) } ?? "\(stage)"
            VideoDisplayEngine.shared.onLogMessage?("Stage starting: \(name)")
        }
        cl.stageComplete = { stage in
            let name = LiGetStageName(stage).map { String(cString: $0) } ?? "\(stage)"
            VideoDisplayEngine.shared.onLogMessage?("Stage complete: \(name)")
        }
        cl.stageFailed = { stage, code in
            let name = LiGetStageName(stage).map { String(cString: $0) } ?? "\(stage)"
            VideoDisplayEngine.shared.onLogMessage?("Stage FAILED: \(name) code=\(code)")
        }
        cl.connectionStarted = {
            VideoDisplayEngine.shared.onLogMessage?("Connection started")
        }
        cl.connectionTerminated = { code in
            VideoDisplayEngine.shared.onLogMessage?("Connection terminated: code=\(code)")
            VideoDisplayEngine.shared.onConnectionTerminated?(code)
        }
        return cl
    }

    private func handleSetup(format: Int32, width: Int32, height: Int32) -> Int32 {
        lock.lock()
        negotiatedFormat = format
        isHEVC = (format & VIDEO_FORMAT_MASK_H265) != 0
        self.width = Int(width)
        self.height = Int(height)
        vpsList.removeAll()
        spsList.removeAll()
        ppsList.removeAll()
        formatDescription = nil
        needsIDR = true
        streamActive = true
        lastStatTimeNs = DispatchTime.now().uptimeNanoseconds
        frameCountWindow = 0
        droppedCountWindow = 0
        totalEnqueueUsWindow = 0
        totalNetAssembleUsWindow = 0
        totalHostLatencyTenthsMsWindow = 0
        hostLatencySamplesWindow = 0
        lock.unlock()

        DispatchQueue.main.async { self.displayLayer.flushAndRemoveImage() }
        return 0
    }

    private func handleStop() {
        lock.lock()
        streamActive = false
        lock.unlock()
    }

    private func handleSubmitDecodeUnit(_ du: PDECODE_UNIT) -> Int32 {
        let submitStartNs = DispatchTime.now().uptimeNanoseconds
        let unit = du.pointee
        let isIDR = (unit.frameType == FRAME_TYPE_IDR)

        lock.lock()
        defer { lock.unlock() }
        guard streamActive else { return DR_OK }

        if displayLayer.status == .failed {
            needsIDR = true
            formatDescription = nil
            DispatchQueue.main.async { self.displayLayer.flushAndRemoveImage() }
            return DR_NEED_IDR
        }

        if !isIDR && needsIDR { return DR_NEED_IDR }

        var newVPS: [Data] = []
        var newSPS: [Data] = []
        var newPPS: [Data] = []
        var picAnnexB = Data()
        picAnnexB.reserveCapacity(Int(unit.fullLength))

        var entryPtr = unit.bufferList
        while let e = entryPtr {
            let entry = e.pointee
            let len = Int(entry.length)
            if len > 0 {
                let raw = Data(bytes: entry.data, count: len)
                switch entry.bufferType {
                case BUFFER_TYPE_VPS: newVPS.append(contentsOf: AnnexBParser.splitNALUs(raw))
                case BUFFER_TYPE_SPS: newSPS.append(contentsOf: AnnexBParser.splitNALUs(raw))
                case BUFFER_TYPE_PPS: newPPS.append(contentsOf: AnnexBParser.splitNALUs(raw))
                default: picAnnexB.append(raw)
                }
            }
            entryPtr = entry.next
        }

        if !newVPS.isEmpty || !newSPS.isEmpty || !newPPS.isEmpty {
            let changed = (!newVPS.isEmpty && newVPS != vpsList) || (!newSPS.isEmpty && newSPS != spsList) || (!newPPS.isEmpty && newPPS != ppsList)
            if !newVPS.isEmpty { vpsList = newVPS }
            if !newSPS.isEmpty { spsList = newSPS }
            if !newPPS.isEmpty { ppsList = newPPS }

            if changed || formatDescription == nil {
                guard let desc = buildFormatDescription() else {
                    needsIDR = true
                    return DR_NEED_IDR
                }
                formatDescription = desc
            }
        }

        guard let fmtDesc = formatDescription else {
            needsIDR = true
            return DR_NEED_IDR
        }

        let nalus = AnnexBParser.splitNALUs(picAnnexB)
        guard !nalus.isEmpty else { return DR_OK }
        let avccData = AnnexBParser.packLengthPrefixedAVCC(nalus)

        var blockBuffer: CMBlockBuffer?
        let statusBB = CMBlockBufferCreateWithMemoryBlock(
            allocator: kCFAllocatorDefault, memoryBlock: nil, blockLength: avccData.count,
            blockAllocator: kCFAllocatorDefault, customBlockSource: nil,
            offsetToData: 0, dataLength: avccData.count, flags: 0, blockBufferOut: &blockBuffer
        )
        guard statusBB == kCMBlockBufferNoErr, let bb = blockBuffer else {
            droppedCountWindow += 1
            return DR_NEED_IDR
        }

        let copyStatus = avccData.withUnsafeBytes {
            CMBlockBufferReplaceDataBytes(with: $0.baseAddress!, blockBuffer: bb, offsetIntoDestination: 0, dataLength: avccData.count)
        }
        guard copyStatus == kCMBlockBufferNoErr else {
            droppedCountWindow += 1
            return DR_NEED_IDR
        }

        let pts = CMTimeMake(value: Int64(unit.rtpTimestamp), timescale: 90000)
        var timing = CMSampleTimingInfo(duration: CMTime.invalid, presentationTimeStamp: pts, decodeTimeStamp: CMTime.invalid)
        var sampleSize = avccData.count
        var sampleBuffer: CMSampleBuffer?
        let statusSB = CMSampleBufferCreateReady(
            allocator: kCFAllocatorDefault, dataBuffer: bb, formatDescription: fmtDesc,
            sampleCount: 1, sampleTimingEntryCount: 1, sampleTimingArray: &timing,
            sampleSizeEntryCount: 1, sampleSizeArray: &sampleSize, sampleBufferOut: &sampleBuffer
        )
        guard statusSB == noErr, let sb = sampleBuffer else {
            droppedCountWindow += 1
            return DR_NEED_IDR
        }

        if let arr = CMSampleBufferGetSampleAttachmentsArray(sb, createIfNecessary: true), CFArrayGetCount(arr) > 0 {
            let dict = unsafeBitCast(CFArrayGetValueAtIndex(arr, 0), to: CFMutableDictionary.self)
            CFDictionarySetValue(dict, Unmanaged.passUnretained(kCMSampleAttachmentKey_DisplayImmediately).toOpaque(), Unmanaged.passUnretained(kCFBooleanTrue).toOpaque())
            CFDictionarySetValue(dict, Unmanaged.passUnretained(kCMSampleAttachmentKey_NotSync).toOpaque(), Unmanaged.passUnretained(isIDR ? kCFBooleanFalse : kCFBooleanTrue).toOpaque())
        }

        if isIDR { needsIDR = false }
        displayLayer.enqueue(sb)

        let submitEndNs = DispatchTime.now().uptimeNanoseconds
        frameCountWindow += 1
        totalEnqueueUsWindow += Double(submitEndNs - submitStartNs) / 1000.0
        totalNetAssembleUsWindow += unit.enqueueTimeUs >= unit.receiveTimeUs ? Double(unit.enqueueTimeUs - unit.receiveTimeUs) : 0
        if unit.frameHostProcessingLatency > 0 {
            totalHostLatencyTenthsMsWindow += Double(unit.frameHostProcessingLatency)
            hostLatencySamplesWindow += 1
        }

        let elapsedNs = submitEndNs - lastStatTimeNs
        if elapsedNs >= 1_500_000_000 {
            let sec = Double(elapsedNs) / 1_000_000_000.0
            var rtt: UInt32 = 0
            var rttVar: UInt32 = 0
            _ = LiGetEstimatedRttInfo(&rtt, &rttVar)
            let stats = StreamStats(
                fps: Double(frameCountWindow) / sec,
                enqueueMs: frameCountWindow > 0 ? (totalEnqueueUsWindow / Double(frameCountWindow)) / 1000.0 : 0,
                netAssembleMs: frameCountWindow > 0 ? (totalNetAssembleUsWindow / Double(frameCountWindow)) / 1000.0 : 0,
                hostEncodeMs: hostLatencySamplesWindow > 0 ? (totalHostLatencyTenthsMsWindow / Double(hostLatencySamplesWindow)) / 10.0 : 0,
                rttMs: rtt,
                rttVarianceMs: rttVar,
                droppedFrames: droppedCountWindow,
                codecName: formatName(negotiatedFormat),
                width: width,
                height: height
            )
            frameCountWindow = 0
            droppedCountWindow = 0
            totalEnqueueUsWindow = 0
            totalNetAssembleUsWindow = 0
            totalHostLatencyTenthsMsWindow = 0
            hostLatencySamplesWindow = 0
            lastStatTimeNs = submitEndNs
            DispatchQueue.main.async { [weak self] in self?.onStatsUpdated?(stats) }
        }

        return DR_OK
    }

    private func buildFormatDescription() -> CMVideoFormatDescription? {
        let paramSets: [Data]
        if isHEVC {
            guard !vpsList.isEmpty, !spsList.isEmpty, !ppsList.isEmpty else { return nil }
            paramSets = vpsList + spsList + ppsList
        } else {
            guard !spsList.isEmpty, !ppsList.isEmpty else { return nil }
            paramSets = spsList + ppsList
        }

        var desc: CMVideoFormatDescription?
        let status = withParamSetPointers(paramSets) { ptrs, sizes in
            if isHEVC {
                return CMVideoFormatDescriptionCreateFromHEVCParameterSets(
                    allocator: kCFAllocatorDefault, parameterSetCount: paramSets.count,
                    parameterSetPointers: ptrs, parameterSetSizes: sizes,
                    nalUnitHeaderLength: 4, extensions: nil, formatDescriptionOut: &desc
                )
            } else {
                return CMVideoFormatDescriptionCreateFromH264ParameterSets(
                    allocator: kCFAllocatorDefault, parameterSetCount: paramSets.count,
                    parameterSetPointers: ptrs, parameterSetSizes: sizes,
                    nalUnitHeaderLength: 4, formatDescriptionOut: &desc
                )
            }
        }
        return status == noErr ? desc : nil
    }

    private func withParamSetPointers<T>(_ sets: [Data], body: (UnsafePointer<UnsafePointer<UInt8>>, UnsafePointer<Int>) -> T) -> T {
        let count = sets.count
        var ptrs = [UnsafePointer<UInt8>?](repeating: nil, count: count)
        var sizes = [Int](repeating: 0, count: count)
        func recurse(_ idx: Int) -> T {
            if idx == count {
                let nonNil = ptrs.map { $0! }
                return nonNil.withUnsafeBufferPointer { pBuf in
                    sizes.withUnsafeBufferPointer { sBuf in
                        body(pBuf.baseAddress!, sBuf.baseAddress!)
                    }
                }
            }
            return sets[idx].withUnsafeBytes { raw in
                ptrs[idx] = raw.bindMemory(to: UInt8.self).baseAddress
                sizes[idx] = sets[idx].count
                return recurse(idx + 1)
            }
        }
        return recurse(0)
    }

    private func formatName(_ f: Int32) -> String {
        switch f {
        case VIDEO_FORMAT_H264: return "H.264 4:2:0"
        case VIDEO_FORMAT_H264_HIGH8_444: return "H.264 4:4:4"
        case VIDEO_FORMAT_H265: return "HEVC 4:2:0"
        case VIDEO_FORMAT_H265_MAIN10: return "HEVC Main10"
        case VIDEO_FORMAT_H265_REXT8_444: return "HEVC 4:4:4 8b"
        case VIDEO_FORMAT_H265_REXT10_444: return "HEVC 4:4:4 10b"
        default: return "0x\(String(f, radix: 16))"
        }
    }
}
