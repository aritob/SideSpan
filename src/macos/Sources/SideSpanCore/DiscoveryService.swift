import Foundation
import Network

private final class DiscoveryBox: @unchecked Sendable {
    let lock = NSLock()
    var finished = false
    var hosts: [DiscoveredHost] = []

    func add(_ h: DiscoveredHost) {
        lock.lock()
        hosts.removeAll { $0.serviceName == h.serviceName && $0.interfaceName == h.interfaceName }
        hosts.append(h)
        lock.unlock()
    }

    func best() -> DiscoveredHost? {
        lock.lock()
        defer { lock.unlock() }
        return hosts.first(where: { $0.isWiredEthernet }) ?? hosts.first
    }

    func all() -> [DiscoveredHost] {
        lock.lock()
        defer { lock.unlock() }
        return hosts.sorted { lhs, rhs in
            if lhs.isWiredEthernet != rhs.isWiredEthernet { return lhs.isWiredEthernet }
            return lhs.discoverMs < rhs.discoverMs
        }
    }

    func markFinished() -> Bool {
        lock.lock()
        defer { lock.unlock() }
        if finished { return false }
        finished = true
        return true
    }
}

/// Continuously discovers `_sidespan._udp.local.` hosts via Network.NWBrowser.
/// Strictly prefers `.wiredEthernet` over Wi-Fi and attaches local `%<iface>` scope IDs to `fe80::` addresses.
public final class DiscoveryService {
    public static let serviceType = "_sidespan._udp"
    private let queue = DispatchQueue(label: "dev.sidespan.discovery")
    private let logger: DiagnosticLogger?
    private var continuousBrowser: NWBrowser?


    public var onHostsUpdated: (([DiscoveredHost]) -> Void)?

    public init(logger: DiagnosticLogger? = nil) {
        self.logger = logger
    }

    deinit {
        stopContinuousBrowse()
    }

    public func discoverFirst(timeoutSeconds: Double = 10.0) async -> DiscoveredHost? {
        let startNs = DispatchTime.now().uptimeNanoseconds
        return await withCheckedContinuation { cont in
            let params = NWParameters()
            params.includePeerToPeer = false
            params.requiredInterfaceType = .wiredEthernet
            let browser = NWBrowser(for: .bonjourWithTXTRecord(type: Self.serviceType, domain: "local."), using: params)
            let box = DiscoveryBox()

            @Sendable func finish(_ winner: DiscoveredHost?) {
                guard box.markFinished() else { return }
                browser.cancel()
                cont.resume(returning: winner)
            }

            browser.browseResultsChangedHandler = { [weak self] results, _ in
                let elapsedMs = Double(DispatchTime.now().uptimeNanoseconds - startNs) / 1_000_000.0
                for r in results {
                    guard let host = Self.parseResult(r, elapsedMs: elapsedMs) else { continue }
                    box.add(host)
                    self?.logger?.info("Discovery", "Candidate \(host.serviceName) on \(host.interfaceName)(\(host.interfaceType)) wired=\(host.isWiredEthernet) v4=\(host.ipv4 ?? "none") v6=\(host.ipv6LinkLocal ?? "none")")
                    if host.isWiredEthernet {
                        finish(host)
                        return
                    }
                }
            }

            browser.start(queue: queue)
            queue.asyncAfter(deadline: .now() + timeoutSeconds) {
                finish(box.best())
            }
        }
    }

    public func startContinuousBrowse() {
        guard continuousBrowser == nil else { return }
        let startNs = DispatchTime.now().uptimeNanoseconds
        let params = NWParameters()
        params.includePeerToPeer = false
        params.requiredInterfaceType = .wiredEthernet
        let browser = NWBrowser(for: .bonjourWithTXTRecord(type: Self.serviceType, domain: "local."), using: params)

        browser.browseResultsChangedHandler = { [weak self, weak browser] results, _ in
            let elapsedMs = Double(DispatchTime.now().uptimeNanoseconds - startNs) / 1_000_000.0
            let hosts = results.compactMap { Self.parseResult($0, elapsedMs: elapsedMs) }
            let snapshot = Self.wiredSnapshot(hosts)
            DispatchQueue.main.async { [weak self, weak browser] in
                guard let self = self, let browser = browser, self.continuousBrowser === browser else { return }
                self.onHostsUpdated?(snapshot)
            }
        }

        browser.start(queue: queue)
        self.continuousBrowser = browser
        logger?.info("Discovery", "Continuous NWBrowser started for \(Self.serviceType).local.")
    }

    public static func wiredSnapshot(_ hosts: [DiscoveredHost]) -> [DiscoveredHost] {
        let snapshot = DiscoveryBox()
        for host in hosts where host.isWiredEthernet { snapshot.add(host) }
        return snapshot.all()
    }

    public func stopContinuousBrowse() {
        continuousBrowser?.cancel()
        continuousBrowser = nil
    }

    private static func parseResult(_ r: NWBrowser.Result, elapsedMs: Double) -> DiscoveredHost? {
        guard case let .service(name, _, _, _) = r.endpoint else { return nil }
        var txt: [String: String] = [:]
        if case let .bonjour(record) = r.metadata {
            for key in ["ver", "uuid", "port", "https", "hb", "iface", "ipv4", "ipv6"] {
                if let val = record[key] { txt[key] = val }
            }
        }

        let ifaces = r.interfaces
        let hasWired = ifaces.contains { $0.type == .wiredEthernet }
        let chosenIface = ifaces.first { $0.type == .wiredEthernet } ?? ifaces.first
        let ifaceName = chosenIface?.name ?? ""
        let ifaceType = chosenIface.map { "\($0.type)" } ?? "unknown"

        let rawV4 = txt["ipv4"]?.isEmpty == false ? txt["ipv4"] : nil
        let rawV6 = txt["ipv6"]?.isEmpty == false ? txt["ipv6"] : nil
        let normV6 = rawV6.map { ScopeNormalizer.normalizeHostAddress($0, localInterface: ifaceName) }

        return DiscoveredHost(
            serviceName: name,
            interfaceName: ifaceName,
            interfaceType: ifaceType,
            isWiredEthernet: hasWired,
            ipv4: rawV4,
            ipv6LinkLocal: normV6,
            httpPort: Int(txt["port"] ?? "48989") ?? 48989,
            httpsPort: Int(txt["https"] ?? "48984") ?? 48984,
            hbPort: Int(txt["hb"] ?? "48995") ?? 48995,
            uuid: (txt["uuid"] ?? "").uppercased(),
            discoverMs: elapsedMs
        )
    }
}
