import Foundation

/// Main-thread policy. Only continuous absence while awake releases a manual disconnect.
public struct AutoConnectPolicy {
    public private(set) var suppressedAutoConnectUuids = Set<String>()
    public private(set) var isSystemSleepingOrWaking = false
    private var absentSince: [String: TimeInterval] = [:]
    private var wasActive = false

    public init() {}

    public mutating func suppress(_ uuid: String) {
        guard !uuid.isEmpty else { return }
        suppressedAutoConnectUuids.insert(uuid)
        absentSince.removeValue(forKey: uuid)
    }

    public mutating func resetSuppression() {
        suppressedAutoConnectUuids.removeAll()
        absentSince.removeAll()
    }

    public mutating func willSleep(active: Bool) {
        isSystemSleepingOrWaking = true
        wasActive = active
        absentSince.removeAll()
    }

    public func shouldResume(autoConnect: Bool) -> Bool {
        wasActive && autoConnect
    }

    public mutating func finishWake() {
        isSystemSleepingOrWaking = false
        wasActive = false
    }

    /// Returns the next time to check a still absent host, even without a new discovery event.
    public mutating func updateHosts(_ present: Set<String>, now: TimeInterval) -> TimeInterval? {
        guard !isSystemSleepingOrWaking else { return nil }
        var next: TimeInterval?
        for uuid in suppressedAutoConnectUuids {
            if present.contains(uuid) {
                absentSince.removeValue(forKey: uuid)
                continue
            }
            let start = absentSince[uuid] ?? now
            absentSince[uuid] = start
            let remaining = start + 3 - now
            if remaining <= 0 {
                suppressedAutoConnectUuids.remove(uuid)
                absentSince.removeValue(forKey: uuid)
            } else {
                next = min(next ?? remaining, remaining)
            }
        }
        return next
    }

    public func allows(_ uuid: String) -> Bool {
        !isSystemSleepingOrWaking && !suppressedAutoConnectUuids.contains(uuid)
    }
}
