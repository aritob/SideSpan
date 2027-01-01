import Foundation

/// Main-thread policy. Only continuous absence while awake releases a manual disconnect.
public struct AutoConnectPolicy {
    public private(set) var suppressedAutoConnectUuids = Set<String>()
    public private(set) var isSystemSleepingOrWaking = false
    private var absentSince: [String: TimeInterval] = [:]
    private var awaitingObservation = Set<String>()
    // nil before the first sleep. A resumed session can be cancelled before
    // the new browser delivers even its first (possibly empty) snapshot.
    private var wakeHosts: Set<String>?
    private var sleeping = false
    public private(set) var generation: UInt64 = 0

    public init() {}

    public mutating func suppress(_ uuid: String) {
        guard !uuid.isEmpty else { return }
        suppressedAutoConnectUuids.insert(uuid)
        if let wakeHosts = wakeHosts, !wakeHosts.contains(uuid) {
            awaitingObservation.insert(uuid)
        }
        absentSince.removeValue(forKey: uuid)
    }

    public mutating func resetSuppression() {
        suppressedAutoConnectUuids.removeAll()
        absentSince.removeAll()
        awaitingObservation.removeAll()
    }

    public mutating func release(_ uuid: String) {
        suppressedAutoConnectUuids.remove(uuid)
        awaitingObservation.remove(uuid)
        absentSince.removeValue(forKey: uuid)
    }

    public mutating func willSleep() {
        generation &+= 1
        sleeping = true
        wakeHosts = []
        isSystemSleepingOrWaking = true
        absentSince.removeAll()
        awaitingObservation = suppressedAutoConnectUuids
    }

    public mutating func didWake() -> UInt64? {
        guard sleeping else { return nil }
        sleeping = false
        return generation
    }

    public func canResume(_ token: UInt64, state: ClientState) -> Bool {
        token == generation && !sleeping && state == .sleeping
    }

    public mutating func finishWake(_ token: UInt64) -> Bool {
        guard token == generation, !sleeping, isSystemSleepingOrWaking else { return false }
        isSystemSleepingOrWaking = false
        return true
    }

    /// Only a fresh browser snapshot can confirm presence after sleep.
    public mutating func observed(_ present: Set<String>) {
        guard !sleeping else { return }
        if wakeHosts != nil { wakeHosts = present }
        if isSystemSleepingOrWaking {
            awaitingObservation = suppressedAutoConnectUuids.subtracting(present)
        } else {
            awaitingObservation.subtract(present)
        }
    }

    /// Returns the next time to check a still absent host, even without a new discovery event.
    public mutating func updateHosts(_ present: Set<String>, now: TimeInterval) -> TimeInterval? {
        guard !isSystemSleepingOrWaking else { return nil }
        var next: TimeInterval?
        for uuid in suppressedAutoConnectUuids where !awaitingObservation.contains(uuid) {
            if let start = absentSince[uuid], now >= start + 3 {
                release(uuid)
                continue
            }
            if present.contains(uuid) {
                absentSince.removeValue(forKey: uuid)
                continue
            }
            let start = absentSince[uuid] ?? now
            absentSince[uuid] = start
            let remaining = start + 3 - now
            next = min(next ?? remaining, remaining)
        }
        return next
    }

    public func allows(_ uuid: String) -> Bool {
        !isSystemSleepingOrWaking && !suppressedAutoConnectUuids.contains(uuid)
    }
}
