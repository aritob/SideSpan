import Foundation
import Security
import CMoonlightBridge

public struct PairedServerRecord: Codable, Sendable {
    public let sunshineUniqueId: String
    public let serverCertPEM: Data
    public let hostName: String
    public let pairedAtIso: String

    public init(sunshineUniqueId: String, serverCertPEM: Data, hostName: String, pairedAtIso: String = ISO8601DateFormatter().string(from: Date())) {
        self.sunshineUniqueId = sunshineUniqueId.uppercased()
        self.serverCertPEM = serverCertPEM
        self.hostName = hostName
        self.pairedAtIso = pairedAtIso
    }
}

public struct ClientIdentity: Codable, Sendable {
    public let uniqueId: String
    public let certPEM: Data
    public let keyPEM: Data
    public var pairedServers: [String: Data] // legacy key -> certPEM
    public var pairedRecords: [String: PairedServerRecord] // SideSpan hostUuid -> PairedServerRecord

    public init(uniqueId: String,
                certPEM: Data,
                keyPEM: Data,
                pairedServers: [String: Data] = [:],
                pairedRecords: [String: PairedServerRecord] = [:]) {
        self.uniqueId = uniqueId
        self.certPEM = certPEM
        self.keyPEM = keyPEM
        self.pairedServers = pairedServers
        self.pairedRecords = pairedRecords
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.uniqueId = try c.decode(String.self, forKey: .uniqueId)
        self.certPEM = try c.decode(Data.self, forKey: .certPEM)
        self.keyPEM = try c.decode(Data.self, forKey: .keyPEM)
        self.pairedServers = (try? c.decode([String: Data].self, forKey: .pairedServers)) ?? [:]
        self.pairedRecords = (try? c.decode([String: PairedServerRecord].self, forKey: .pairedRecords)) ?? [:]
    }
}

public struct ServerInfo: Sendable {
    public let hostname: String
    public let uniqueId: String
    public let appVersion: String
    public let gfeVersion: String
    public let httpsPort: Int
    public let pairStatus: Int
    public let currentGame: Int
    public let serverCodecModeSupport: Int

    public init(hostname: String,
                uniqueId: String,
                appVersion: String,
                gfeVersion: String,
                httpsPort: Int,
                pairStatus: Int,
                currentGame: Int,
                serverCodecModeSupport: Int) {
        self.hostname = hostname
        self.uniqueId = uniqueId
        self.appVersion = appVersion
        self.gfeVersion = gfeVersion
        self.httpsPort = httpsPort
        self.pairStatus = pairStatus
        self.currentGame = currentGame
        self.serverCodecModeSupport = serverCodecModeSupport
    }
}

public struct AppEntry: Sendable {
    public let id: String
    public let title: String
}

public struct LaunchResult: Sendable {
    public let rtspSessionUrl: String
    public let riKey: Data
    public let riKeyId: UInt32
    public let riKeyIv: Data

    public init(rtspSessionUrl: String, riKey: Data, riKeyId: UInt32, riKeyIv: Data) {
        self.rtspSessionUrl = rtspSessionUrl
        self.riKey = riKey
        self.riKeyId = riKeyId
        self.riKeyIv = riKeyIv
    }
}

public enum PairError: LocalizedError {
    case cryptoFailure(String)
    case keychainFailure(OSStatus, String)
    case pkcs12ImportFailure(OSStatus)
    case httpStatus(Int, String)
    case xmlError(String)
    case protocolError(String)
    case corruptPinnedCertificate
    case pinMismatch
    case serverBusy
    case unauthorized
    case badRequest(String)
    case pairingAlreadyInProgress

    public var errorDescription: String? {
        switch self {
        case .cryptoFailure(let msg): return "Crypto error: \(msg)"
        case .keychainFailure(let s, let op): return "Keychain \(op) failed (OSStatus \(s))"
        case .pkcs12ImportFailure(let s): return "SecPKCS12Import failed (OSStatus \(s))"
        case .httpStatus(let code, let path): return "HTTP \(code) from \(path)"
        case .xmlError(let msg): return "XML error: \(msg)"
        case .protocolError(let msg): return "Protocol error: \(msg)"
        case .corruptPinnedCertificate: return "已保存的主机证书已损坏，请在「维护与诊断」中重置配对后重新配对。"
        case .pinMismatch: return "Pairing verification failed (check PIN and retry)"
        case .serverBusy: return "Host returned 409 conflict (another pairing session may be active)"
        case .unauthorized: return "Host returned 401 unauthorized (client cert not paired or revoked)"
        case .badRequest(let msg): return "Host returned 400 bad request: \(msg)"
        case .pairingAlreadyInProgress: return "A pairing attempt is already in progress"
        }
    }
}

enum RequestBudget {
    @TaskLocal static var expiresAt: TimeInterval?
}

public protocol PairingClientProtocol: AnyObject {
    func fetchServerInfo(host: String, httpPort: Int) async throws -> ServerInfo
    func fetchAppList(host: String, httpsPort: Int, serverCertPEM: Data) async throws -> [AppEntry]
    func launchApp(host: String,
                   appId: String,
                   mode: String,
                   httpsPort: Int,
                   serverCertPEM: Data,
                   currentGame: Int,
                   codecWant444: Bool) async throws -> LaunchResult
    func cancelSession(host: String, httpsPort: Int, serverCertPEM: Data) async
    func pairedServerRecord(forHostUuid uuid: String) -> PairedServerRecord?
    func pairedServerCert(forHostUuid uuid: String) -> Data?
}

public enum CryptoIdentityHelper {
    public static let ephemeralP12Pass = "sidespan-ephemeral-p12"

    public static func generateIdentity() throws -> (identity: ClientIdentity, p12Data: Data) {
        var uidBytes = [UInt8](repeating: 0, count: 8)
        guard ss_random_bytes(&uidBytes, 8) == 0 else {
            throw PairError.cryptoFailure("RAND_bytes failed for uniqueid")
        }
        let uniqueId = uidBytes.map { String(format: "%02X", $0) }.joined()

        var raw = ss_client_identity_t()
        let rc = ss_generate_client_identity(ephemeralP12Pass, &raw)
        defer { ss_free_client_identity(&raw) }
        guard rc == 0, let certPtr = raw.cert_pem, let keyPtr = raw.key_pem, let p12Ptr = raw.p12_der else {
            throw PairError.cryptoFailure("ss_generate_client_identity failed (\(rc))")
        }

        let identity = ClientIdentity(
            uniqueId: uniqueId,
            certPEM: Data(bytes: certPtr, count: raw.cert_pem_len),
            keyPEM: Data(bytes: keyPtr, count: raw.key_pem_len),
            pairedServers: [:]
        )
        let p12 = Data(bytes: p12Ptr, count: raw.p12_der_len)
        return (identity, p12)
    }

    public static func sha256Hex(of data: Data) -> String {
        var out = [UInt8](repeating: 0, count: 32)
        var outLen = 0
        let rc = data.withUnsafeBytes {
            ss_hash(true, $0.bindMemory(to: UInt8.self).baseAddress, data.count, &out, &outLen)
        }
        guard rc == 0 else { return "" }
        return out.prefix(outLen).map { String(format: "%02x", $0) }.joined()
    }

    public static func buildP12(certPEM: Data, keyPEM: Data) throws -> Data {
        var outP12: UnsafeMutablePointer<UInt8>?
        var outLen = 0
        let rc = certPEM.withUnsafeBytes { cBuf in
            keyPEM.withUnsafeBytes { kBuf in
                ss_build_p12(
                    cBuf.bindMemory(to: UInt8.self).baseAddress, certPEM.count,
                    kBuf.bindMemory(to: UInt8.self).baseAddress, keyPEM.count,
                    ephemeralP12Pass,
                    &outP12, &outLen
                )
            }
        }
        defer { if let p = outP12 { ss_free(p) } }
        guard rc == 0, let ptr = outP12, outLen > 0 else {
            throw PairError.cryptoFailure("ss_build_p12 failed (\(rc))")
        }
        return Data(bytes: ptr, count: outLen)
    }
}

/// Explicit TLS server trust policy (prevents accidental nil-to-TOFU downgrade).
public enum ServerTrustPolicy: Equatable, Sendable {
    case initialPairingTOFU
    case pinnedDER(Data)
}

/// Strict fail-closed certificate pinning delegate.
/// When policy is `.pinnedDER`, ANY missing, empty, or mismatched certificate chain cancels the challenge.
public final class PinningSessionDelegate: NSObject, URLSessionDelegate {
    private let credential: URLCredential
    private let trustPolicy: ServerTrustPolicy

    public init(credential: URLCredential, trustPolicy: ServerTrustPolicy) {
        self.credential = credential
        self.trustPolicy = trustPolicy
    }

    public static func shouldTrustLeafDER(policy: ServerTrustPolicy, actualDER: Data?) -> Bool {
        switch policy {
        case .initialPairingTOFU:
            return true
        case .pinnedDER(let expected):
            guard !expected.isEmpty, let actual = actualDER, !actual.isEmpty else {
                return false
            }
            return actual == expected
        }
    }

    public static func requirePinnedPolicy(fromPEM pemData: Data) throws -> ServerTrustPolicy {
        guard let str = String(data: pemData, encoding: .utf8) else {
            throw PairError.corruptPinnedCertificate
        }
        let base64 = str.components(separatedBy: .newlines)
            .filter { !$0.hasPrefix("-----") && !$0.trimmingCharacters(in: .whitespaces).isEmpty }
            .joined()
        guard !base64.isEmpty, let der = Data(base64Encoded: base64), !der.isEmpty else {
            throw PairError.corruptPinnedCertificate
        }
        return .pinnedDER(der)
    }

    public func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge,
                           completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        let method = challenge.protectionSpace.authenticationMethod
        if method == NSURLAuthenticationMethodClientCertificate {
            completionHandler(.useCredential, credential)
            return
        }
        if method == NSURLAuthenticationMethodServerTrust, let trust = challenge.protectionSpace.serverTrust {
            let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate]
            let actualDER = chain?.first.map { SecCertificateCopyData($0) as Data }
            if Self.shouldTrustLeafDER(policy: trustPolicy, actualDER: actualDER) {
                completionHandler(.useCredential, URLCredential(trust: trust))
            } else {
                completionHandler(.cancelAuthenticationChallenge, nil)
            }
            return
        }
        completionHandler(.performDefaultHandling, nil)
    }
}

/// Manages macOS Keychain client identity (`dev.sidespan.client`) and full GameStream pairing/session HTTPS APIs.
public final class PairingStore: PairingClientProtocol {
    public static let keychainService = "dev.sidespan.client"
    private static let keychainAccount = "client-identity-v1"

    private let fileFallbackURL: URL?
    private let logger: DiagnosticLogger?
    private let plainSession: URLSession
    private let pairLock = NSLock()
    private var isPairing = false
    private let cacheLock = NSRecursiveLock()
    private var identityCache: ClientIdentity?
    public private(set) var cachedIdentity: ClientIdentity? {
        get { cacheLock.lock(); defer { cacheLock.unlock() }; return identityCache }
        set { cacheLock.lock(); defer { cacheLock.unlock() }; identityCache = newValue }
    }

    public init(fileFallbackURL: URL? = nil, logger: DiagnosticLogger? = nil) {
        self.fileFallbackURL = fileFallbackURL
        self.logger = logger
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = 120
        cfg.timeoutIntervalForResource = 180
        self.plainSession = URLSession(configuration: cfg)
    }

    public func loadOrCreateIdentity() throws -> ClientIdentity {
        if let existing = try loadIdentity() {
            cachedIdentity = existing
            return existing
        }
        let generated = try CryptoIdentityHelper.generateIdentity()
        try saveIdentity(generated.identity)
        cachedIdentity = generated.identity
        return generated.identity
    }

    public func loadIdentity() throws -> ClientIdentity? {
        cacheLock.lock()
        defer { cacheLock.unlock() }
        let identity = try readIdentity()
        cachedIdentity = identity
        return identity
    }

    private func readIdentity() throws -> ClientIdentity? {
        if let url = fileFallbackURL {
            guard FileManager.default.fileExists(atPath: url.path) else { return nil }
            let data = try Data(contentsOf: url)
            return try JSONDecoder().decode(ClientIdentity.self, from: data)
        }

        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: Self.keychainService,
            kSecAttrAccount as String: Self.keychainAccount,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne
        ]
        var item: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &item)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let data = item as? Data else {
            throw PairError.keychainFailure(status, "SecItemCopyMatching")
        }
        return try JSONDecoder().decode(ClientIdentity.self, from: data)
    }

    public func saveIdentity(_ identity: ClientIdentity) throws {
        cacheLock.lock()
        defer { cacheLock.unlock() }
        let data = try JSONEncoder().encode(identity)

        if let url = fileFallbackURL {
            try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try data.write(to: url, options: [.atomic])
            try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
            cachedIdentity = identity
            return
        }

        let match: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: Self.keychainService,
            kSecAttrAccount as String: Self.keychainAccount
        ]
        let updateStatus = SecItemUpdate(match as CFDictionary, [kSecValueData as String: data] as CFDictionary)
        if updateStatus == errSecSuccess { cachedIdentity = identity; return }
        if updateStatus != errSecItemNotFound {
            throw PairError.keychainFailure(updateStatus, "SecItemUpdate")
        }

        var addQuery = match
        addQuery[kSecValueData as String] = data
        addQuery[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        let addStatus = SecItemAdd(addQuery as CFDictionary, nil)
        guard addStatus == errSecSuccess else {
            throw PairError.keychainFailure(addStatus, "SecItemAdd")
        }
        cachedIdentity = identity
    }

    public func pairedServerRecord(forHostUuid uuid: String) -> PairedServerRecord? {
        cacheLock.lock()
        defer { cacheLock.unlock() }
        if cachedIdentity == nil { _ = try? loadIdentity() }
        let key = uuid.uppercased()
        if let rec = cachedIdentity?.pairedRecords[key] {
            return rec
        }
        if let legacyCert = cachedIdentity?.pairedServers[key] {
            return PairedServerRecord(sunshineUniqueId: key, serverCertPEM: legacyCert, hostName: "")
        }
        return nil
    }

    public func pairedServerCert(forHostUuid uuid: String) -> Data? {
        return pairedServerRecord(forHostUuid: uuid)?.serverCertPEM
    }

    public func resetPairing() throws {
        cacheLock.lock()
        defer { cacheLock.unlock() }
        if let url = fileFallbackURL {
            if FileManager.default.fileExists(atPath: url.path) {
                try FileManager.default.removeItem(at: url)
            }
            cachedIdentity = nil
            return
        }
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: Self.keychainService,
            kSecAttrAccount as String: Self.keychainAccount
        ]
        let status = SecItemDelete(query as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound else {
            throw PairError.keychainFailure(status, "SecItemDelete")
        }
        cachedIdentity = nil
    }

    public func verifyPinnedCertificate(hostUuid: String, candidateCertPEM: Data) -> Bool {
        guard let stored = pairedServerCert(forHostUuid: hostUuid) else { return false }
        return CryptoIdentityHelper.sha256Hex(of: stored) == CryptoIdentityHelper.sha256Hex(of: candidateCertPEM)
    }

    public func fetchServerInfo(host: String, httpPort: Int) async throws -> ServerInfo {
        let identity = try loadOrCreateIdentity()
        let hostPart = ScopeNormalizer.formatURLHost(host)
        let urlStr = "http://\(hostPart):\(httpPort)/serverinfo?uniqueid=\(identity.uniqueId)&uuid=\(UUID().uuidString)"
        let data = try await httpGet(urlStr, session: plainSession)
        let tags = parseSimpleXMLTags(data)
        return ServerInfo(
            hostname: tags["hostname"] ?? host,
            uniqueId: (tags["uniqueid"] ?? "").uppercased(),
            appVersion: tags["appversion"] ?? "7.1.431.-1",
            gfeVersion: tags["GfeVersion"] ?? "",
            httpsPort: Int(tags["HttpsPort"] ?? "48984") ?? 48984,
            pairStatus: Int(tags["PairStatus"] ?? "0") ?? 0,
            currentGame: Int(tags["currentgame"] ?? "0") ?? 0,
            serverCodecModeSupport: Int(tags["ServerCodecModeSupport"] ?? "0") ?? 0
        )
    }

    private func tryBeginPairing() -> Bool {
        pairLock.lock()
        defer { pairLock.unlock() }
        if isPairing { return false }
        isPairing = true
        return true
    }

    private func endPairing() {
        pairLock.lock()
        isPairing = false
        pairLock.unlock()
    }

    public func pair(host: String, httpPort: Int, pin: String, serverInfo: ServerInfo, sideSpanHostUuid: String? = nil) async throws -> Data {
        guard tryBeginPairing() else {
            throw PairError.pairingAlreadyInProgress
        }
        defer { endPairing() }

        var identity = try loadOrCreateIdentity()
        let hostPart = ScopeNormalizer.formatURLHost(host)
        let major = Int(serverInfo.appVersion.split(separator: ".").first ?? "7") ?? 7
        let useSHA256 = major >= 7
        let hashLen = useSHA256 ? 32 : 20

        let salt = try randomBytes(16)
        var saltedPin = salt
        saltedPin.append(contentsOf: pin.utf8)
        let aesKey = Data(try hash(useSHA256: useSHA256, data: saltedPin).prefix(16))

        logger?.info("Pairing", "Initiating GameStream 5-step pairing with \(serverInfo.hostname)")
        let step1URL = "http://\(hostPart):\(httpPort)/pair?uniqueid=\(identity.uniqueId)&uuid=\(UUID().uuidString)&devicename=roth&updateState=1&phrase=getservercert&salt=\(hexEncode(salt))&clientcert=\(hexEncode(identity.certPEM))"
        let s1 = parseSimpleXMLTags(try await httpGet(step1URL, session: plainSession))
        try Task.checkCancellation()
        guard s1["paired"] == "1", let plainCertHex = s1["plaincert"], let serverCertPEM = hexDecode(plainCertHex) else {
            throw PairError.protocolError("Step 1 getservercert failed")
        }

        do {
            let clientChallenge = try randomBytes(16)
            let encCC = try aesEncryptECB(key16: aesKey, input: clientChallenge)
            let step2URL = "http://\(hostPart):\(httpPort)/pair?uniqueid=\(identity.uniqueId)&uuid=\(UUID().uuidString)&devicename=roth&updateState=1&clientchallenge=\(hexEncode(encCC))"
            let s2 = parseSimpleXMLTags(try await httpGet(step2URL, session: plainSession))
            try Task.checkCancellation()
            guard s2["paired"] == "1", let respHex = s2["challengeresponse"], let encResp = hexDecode(respHex) else {
                throw PairError.protocolError("Step 2 clientchallenge failed")
            }

            let decResp = try aesDecryptECB(key16: aesKey, input: encResp)
            guard decResp.count >= hashLen + 16 else {
                throw PairError.protocolError("Step 2 response too short")
            }
            let serverResponse = decResp.prefix(hashLen)
            let serverChallenge = decResp.subdata(in: hashLen..<(hashLen + 16))

            let clientSecret = try randomBytes(16)
            let clientCertSig = try extractCertSignature(certPEM: identity.certPEM)
            var plain = Data()
            plain.append(serverChallenge)
            plain.append(clientCertSig)
            plain.append(clientSecret)
            let encSCR = try aesEncryptECB(key16: aesKey, input: try hash(useSHA256: useSHA256, data: plain))
            let step3URL = "http://\(hostPart):\(httpPort)/pair?uniqueid=\(identity.uniqueId)&uuid=\(UUID().uuidString)&devicename=roth&updateState=1&serverchallengeresp=\(hexEncode(encSCR))"
            let s3 = parseSimpleXMLTags(try await httpGet(step3URL, session: plainSession))
            try Task.checkCancellation()
            guard s3["paired"] == "1", let psHex = s3["pairingsecret"], let serverPS = hexDecode(psHex), serverPS.count > 16 else {
                throw PairError.protocolError("Step 3 serverchallengeresp failed")
            }

            let serverSecret = Data(serverPS.prefix(16))
            let serverSecretSig = Data(serverPS.suffix(from: 16))
            guard verifySignature(certPEM: serverCertPEM, useSHA256: useSHA256, data: serverSecret, sig: serverSecretSig) else {
                throw PairError.protocolError("Server signature verification failed")
            }

            let serverCertSig = try extractCertSignature(certPEM: serverCertPEM)
            var expectedPlain = Data()
            expectedPlain.append(clientChallenge)
            expectedPlain.append(serverCertSig)
            expectedPlain.append(serverSecret)
            guard try hash(useSHA256: useSHA256, data: expectedPlain) == Data(serverResponse) else {
                throw PairError.pinMismatch
            }

            let clientSig = try signData(keyPEM: identity.keyPEM, useSHA256: useSHA256, data: clientSecret)
            var clientPS = Data()
            clientPS.append(clientSecret)
            clientPS.append(clientSig)
            let step4URL = "http://\(hostPart):\(httpPort)/pair?uniqueid=\(identity.uniqueId)&uuid=\(UUID().uuidString)&devicename=roth&updateState=1&clientpairingsecret=\(hexEncode(clientPS))"
            let s4 = parseSimpleXMLTags(try await httpGet(step4URL, session: plainSession))
            try Task.checkCancellation()
            guard s4["paired"] == "1" else { throw PairError.pinMismatch }

            let mtls = try makeMTLSSession(identity: identity, serverCertPEM: serverCertPEM)
            defer { mtls.session.invalidateAndCancel(); mtls.cleanup() }
            let step5URL = "https://\(hostPart):\(serverInfo.httpsPort)/pair?uniqueid=\(identity.uniqueId)&uuid=\(UUID().uuidString)&devicename=roth&updateState=1&phrase=pairchallenge"
            let s5 = parseSimpleXMLTags(try await httpGet(step5URL, session: mtls.session))
            try Task.checkCancellation()
            guard s5["paired"] == "1" else { throw PairError.protocolError("Step 5 HTTPS pairchallenge failed") }

            guard let ssUuid = sideSpanHostUuid?.uppercased(), !ssUuid.isEmpty else {
                throw PairError.protocolError("Missing SideSpan host UUID")
            }
            let rec = PairedServerRecord(sunshineUniqueId: serverInfo.uniqueId, serverCertPEM: serverCertPEM, hostName: serverInfo.hostname)
            identity.pairedRecords[ssUuid] = rec
            identity.pairedServers[serverInfo.uniqueId.uppercased()] = serverCertPEM
            try Task.checkCancellation()
            try saveIdentity(identity)
            logger?.info("Pairing", "Paired & pinned SideSpan hostUuid=\(ssUuid) (sunshineUniqueId=\(serverInfo.uniqueId))")
            return serverCertPEM
        } catch {
            _ = try? await httpGet("http://\(hostPart):\(httpPort)/unpair?uniqueid=\(identity.uniqueId)&uuid=\(UUID().uuidString)", session: plainSession)
            throw error
        }
    }

    public func fetchAppList(host: String, httpsPort: Int, serverCertPEM: Data) async throws -> [AppEntry] {
        let identity = try loadOrCreateIdentity()
        let hostPart = ScopeNormalizer.formatURLHost(host)
        let mtls = try makeMTLSSession(identity: identity, serverCertPEM: serverCertPEM)
        defer { mtls.session.invalidateAndCancel(); mtls.cleanup() }
        let urlStr = "https://\(hostPart):\(httpsPort)/applist?uniqueid=\(identity.uniqueId)&uuid=\(UUID().uuidString)"
        let data = try await httpGet(urlStr, session: mtls.session)
        return parseAppListXML(data)
    }

    public func launchApp(host: String,
                          appId: String,
                          mode: String,
                          httpsPort: Int,
                          serverCertPEM: Data,
                          currentGame: Int,
                          codecWant444: Bool) async throws -> LaunchResult {
        let identity = try loadOrCreateIdentity()
        let hostPart = ScopeNormalizer.formatURLHost(host)
        let mtls = try makeMTLSSession(identity: identity, serverCertPEM: serverCertPEM)
        defer { mtls.session.invalidateAndCancel(); mtls.cleanup() }

        let riKey = try randomBytes(16)
        let riKeyIdBytes = try randomBytes(4)
        let riKeyId = riKeyIdBytes.withUnsafeBytes { $0.load(as: UInt32.self).bigEndian }
        var riKeyIv = Data(repeating: 0, count: 16)
        riKeyIv.replaceSubrange(0..<4, with: riKeyIdBytes)

        let verb = (currentGame != 0) ? "resume" : "launch"
        let extra = LiGetLaunchUrlQueryParameters().map { String(cString: $0) } ?? ""
        let chroma = codecWant444 ? "&corever=1" : ""
        let urlStr = "https://\(hostPart):\(httpsPort)/\(verb)?uniqueid=\(identity.uniqueId)&uuid=\(UUID().uuidString)&appid=\(appId)&mode=\(mode)&additionalStates=1&sops=0&rikey=\(hexEncode(riKey))&rikeyid=\(riKeyId)&localAudioPlayMode=1&surroundAudioInfo=196610&remoteControllersBitmap=0&gcmap=0\(chroma)\(extra)"
        let data = try await httpGet(urlStr, session: mtls.session)
        let tags = parseSimpleXMLTags(data)
        if let code = tags["status_code"], code != "200" {
            throw PairError.xmlError("status_code=\(code) msg=\(tags["status_message"] ?? "")")
        }
        guard let sessionUrl = tags["sessionUrl0"], !sessionUrl.isEmpty else {
            throw PairError.xmlError("Missing sessionUrl0")
        }
        return LaunchResult(rtspSessionUrl: sessionUrl, riKey: riKey, riKeyId: riKeyId, riKeyIv: riKeyIv)
    }

    public func cancelSession(host: String, httpsPort: Int, serverCertPEM: Data) async {
        guard let identity = try? loadOrCreateIdentity(),
              let mtls = try? makeMTLSSession(identity: identity, serverCertPEM: serverCertPEM) else { return }
        defer { mtls.session.invalidateAndCancel(); mtls.cleanup() }
        let hostPart = ScopeNormalizer.formatURLHost(host)
        let urlStr = "https://\(hostPart):\(httpsPort)/cancel?uniqueid=\(identity.uniqueId)&uuid=\(UUID().uuidString)"
        _ = try? await httpGet(urlStr, session: mtls.session)
    }

    private func makeMTLSSession(identity: ClientIdentity, serverCertPEM: Data) throws -> (session: URLSession, cleanup: () -> Void) {
        // B2 fail-closed: ALWAYS require a valid pinned DER when a serverCertPEM is provided.
        // Never silently downgrade a corrupt/empty PEM to .initialPairingTOFU.
        let policy = try PinningSessionDelegate.requirePinnedPolicy(fromPEM: serverCertPEM)
        return try makeMTLSSession(identity: identity, trustPolicy: policy)
    }

    private func makeMTLSSession(identity: ClientIdentity, trustPolicy: ServerTrustPolicy) throws -> (session: URLSession, cleanup: () -> Void) {
        let p12Data = try CryptoIdentityHelper.buildP12(certPEM: identity.certPEM, keyPEM: identity.keyPEM)
        let tmpKcPath = "/tmp/sidespan-kc-\(UUID().uuidString).keychain-db"
        var rawId: UnsafeMutableRawPointer?
        var rawKc: UnsafeMutableRawPointer?
        let rc = p12Data.withUnsafeBytes { buf in
            ss_import_p12_ephemeral(
                buf.bindMemory(to: UInt8.self).baseAddress, p12Data.count,
                CryptoIdentityHelper.ephemeralP12Pass,
                tmpKcPath,
                &rawId,
                &rawKc
            )
        }
        guard rc == 0, let idPtr = rawId else {
            throw PairError.pkcs12ImportFailure(OSStatus(rc))
        }
        let secId = Unmanaged<SecIdentity>.fromOpaque(idPtr).takeRetainedValue()
        let kcPtr = rawKc
        let cleanup: () -> Void = {
            ss_cleanup_temp_keychain(kcPtr, tmpKcPath)
        }
        let cred = URLCredential(identity: secId, certificates: nil, persistence: .none)
        let delegate = PinningSessionDelegate(credential: cred, trustPolicy: trustPolicy)
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = 15
        let session = URLSession(configuration: cfg, delegate: delegate, delegateQueue: nil)
        return (session, cleanup)
    }

    private func httpGet(_ urlString: String, session: URLSession) async throws -> Data {
        guard let url = URL(string: urlString) else { throw PairError.protocolError("Invalid URL") }
        try Task.checkCancellation()
        let remaining = RequestBudget.expiresAt.map { $0 - ProcessInfo.processInfo.systemUptime } ?? .infinity
        guard remaining > 0 else { throw CancellationError() }
        let limit = url.path == "/serverinfo" ? 15 : session.configuration.timeoutIntervalForRequest
        let request = URLRequest(url: url, timeoutInterval: min(limit, remaining))
        // Foundation propagates cancellation to the underlying data task.
        let (data, response) = try await session.data(for: request)
        guard let http = response as? HTTPURLResponse else { throw PairError.protocolError("Non-HTTP response") }
        switch http.statusCode {
        case 200..<300: return data
        case 409: throw PairError.serverBusy
        case 401: throw PairError.unauthorized
        case 400: throw PairError.badRequest(url.path)
        default: throw PairError.httpStatus(http.statusCode, url.path)
        }
    }

    private func randomBytes(_ count: Int) throws -> Data {
        var buf = [UInt8](repeating: 0, count: count)
        guard ss_random_bytes(&buf, count) == 0 else { throw PairError.cryptoFailure("RAND_bytes failed") }
        return Data(buf)
    }

    private func hash(useSHA256: Bool, data: Data) throws -> Data {
        var out = [UInt8](repeating: 0, count: 32)
        var outLen = 0
        let rc = data.withUnsafeBytes {
            ss_hash(useSHA256, $0.bindMemory(to: UInt8.self).baseAddress, data.count, &out, &outLen)
        }
        guard rc == 0 else { throw PairError.cryptoFailure("ss_hash failed") }
        return Data(out.prefix(outLen))
    }

    private func aesEncryptECB(key16: Data, input: Data) throws -> Data {
        var out = [UInt8](repeating: 0, count: input.count)
        let rc = key16.withUnsafeBytes { k in
            input.withUnsafeBytes { inp in
                ss_aes128_ecb_encrypt(k.bindMemory(to: UInt8.self).baseAddress, inp.bindMemory(to: UInt8.self).baseAddress, input.count, &out)
            }
        }
        guard rc == 0 else { throw PairError.cryptoFailure("AES encrypt failed") }
        return Data(out)
    }

    private func aesDecryptECB(key16: Data, input: Data) throws -> Data {
        var out = [UInt8](repeating: 0, count: input.count)
        let rc = key16.withUnsafeBytes { k in
            input.withUnsafeBytes { inp in
                ss_aes128_ecb_decrypt(k.bindMemory(to: UInt8.self).baseAddress, inp.bindMemory(to: UInt8.self).baseAddress, input.count, &out)
            }
        }
        guard rc == 0 else { throw PairError.cryptoFailure("AES decrypt failed") }
        return Data(out)
    }

    private func extractCertSignature(certPEM: Data) throws -> Data {
        var ptr: UnsafeMutablePointer<UInt8>?
        var len = 0
        let rc = certPEM.withUnsafeBytes {
            ss_extract_cert_signature($0.bindMemory(to: UInt8.self).baseAddress, certPEM.count, &ptr, &len)
        }
        defer { if let p = ptr { ss_free(p) } }
        guard rc == 0, let p = ptr else { throw PairError.cryptoFailure("extractCertSignature failed") }
        return Data(bytes: p, count: len)
    }

    private func signData(keyPEM: Data, useSHA256: Bool, data: Data) throws -> Data {
        var ptr: UnsafeMutablePointer<UInt8>?
        var len = 0
        let rc = keyPEM.withUnsafeBytes { k in
            data.withUnsafeBytes { d in
                ss_sign_data(k.bindMemory(to: UInt8.self).baseAddress, keyPEM.count, useSHA256, d.bindMemory(to: UInt8.self).baseAddress, data.count, &ptr, &len)
            }
        }
        defer { if let p = ptr { ss_free(p) } }
        guard rc == 0, let p = ptr else { throw PairError.cryptoFailure("ss_sign_data failed") }
        return Data(bytes: p, count: len)
    }

    private func verifySignature(certPEM: Data, useSHA256: Bool, data: Data, sig: Data) -> Bool {
        let rc = certPEM.withUnsafeBytes { c in
            data.withUnsafeBytes { d in
                sig.withUnsafeBytes { s in
                    ss_verify_signature(c.bindMemory(to: UInt8.self).baseAddress, certPEM.count, useSHA256, d.bindMemory(to: UInt8.self).baseAddress, data.count, s.bindMemory(to: UInt8.self).baseAddress, sig.count)
                }
            }
        }
        return rc == 1
    }

    private func hexEncode(_ data: Data) -> String { data.map { String(format: "%02x", $0) }.joined() }

    private func hexDecode(_ hex: String) -> Data? {
        let chars = Array(hex.trimmingCharacters(in: .whitespacesAndNewlines))
        guard chars.count % 2 == 0 else { return nil }
        var out = Data(capacity: chars.count / 2)
        var i = 0
        while i < chars.count {
            guard let b = UInt8(String(chars[i..<(i + 2)]), radix: 16) else { return nil }
            out.append(b)
            i += 2
        }
        return out
    }

    private func parseSimpleXMLTags(_ data: Data) -> [String: String] {
        guard let xml = String(data: data, encoding: .utf8) else { return [:] }
        var dict: [String: String] = [:]
        if let r = xml.range(of: #"status_code="([^"]+)""#, options: .regularExpression) {
            dict["status_code"] = String(xml[r]).replacingOccurrences(of: "status_code=\"", with: "").replacingOccurrences(of: "\"", with: "")
        }
        if let r = xml.range(of: #"status_message="([^"]+)""#, options: .regularExpression) {
            dict["status_message"] = String(xml[r]).replacingOccurrences(of: "status_message=\"", with: "").replacingOccurrences(of: "\"", with: "")
        }
        if let regex = try? NSRegularExpression(pattern: #"<([A-Za-z0-9_]+)>([^<]*)</\1>"#) {
            let ns = xml as NSString
            for m in regex.matches(in: xml, range: NSRange(location: 0, length: ns.length)) {
                dict[ns.substring(with: m.range(at: 1))] = ns.substring(with: m.range(at: 2))
            }
        }
        return dict
    }

    private func parseAppListXML(_ data: Data) -> [AppEntry] {
        guard let xml = String(data: data, encoding: .utf8),
              let regex = try? NSRegularExpression(pattern: #"<App>(.*?)</App>"#, options: [.dotMatchesLineSeparators]) else { return [] }
        let ns = xml as NSString
        var list: [AppEntry] = []
        for m in regex.matches(in: xml, range: NSRange(location: 0, length: ns.length)) {
            let tags = parseSimpleXMLTags(Data(ns.substring(with: m.range(at: 1)).utf8))
            if let id = tags["ID"], let title = tags["AppTitle"] {
                list.append(AppEntry(id: id, title: title))
            }
        }
        return list
    }
}
