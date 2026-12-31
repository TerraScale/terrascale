export const tcpSample = { peerCount: 2, wireBytes: 530.625, upgradeBytes: 469, pushesPerConnection: 48 };
export const assumptions = {
  ociMonthly: 85.87696, cloudflareMonthly: 45, otherMonthly: 10, cpuMultiplier: 2, wireMultiplier: 1.2,
  existingCores: 4, currentCpu: 0.109204, targetCpu: 0.5, monthlyHours: 730, additionalCoreMonthly: 15.995,
  egressPerGiB: 0.01675, objectCallsPerMillionUsd: 0.34, cardFraction: 0.0399, writeFraction: 0.1,
  replicationBytesPerWrite: tcpSample.peerCount * (tcpSample.wireBytes + tcpSample.upgradeBytes / tcpSample.pushesPerConnection),
  objectCallsPerWrite: 0.01, hotFraction: 0.8, copies: 4, indexFactor: 1.2,
  volumeGiBMonth: 0.0425, objectGiBMonth: 0.0255,
};
export const goals = { operationsPerMillionUsd: 0.01, storagePerGiBMonthUsd: 0.05, contributionMargin: 0.9 };
export const price = (volumeM: number, cpuUs: number, responseBytes: number, writes: number, a = assumptions) => {
  const seconds = a.monthlyHours * 3600;
  const headroom = a.existingCores * (a.targetCpu - a.currentCpu) * seconds;
  const extraNodes = Math.max(0, Math.ceil((volumeM * cpuUs * a.cpuMultiplier - headroom) / (seconds * a.targetCpu)));
  const fixed = (a.ociMonthly + a.cloudflareMonthly + a.otherMonthly + extraNodes * a.additionalCoreMonthly) / volumeM;
  const transfer = (responseBytes * a.wireMultiplier + writes * a.replicationBytesPerWrite) * 1e6 / 2 ** 30 * a.egressPerGiB;
  const objects = writes * a.objectCallsPerWrite * a.objectCallsPerMillionUsd;
  const spareCapacityCost = transfer + objects;
  const cost = fixed + spareCapacityCost;
  const scaleOutCost = spareCapacityCost + cpuUs * a.cpuMultiplier * a.additionalCoreMonthly / (seconds * a.targetCpu);
  const margins = [0.75, 0.65].map(rate => {
    const margin = 1 - a.cardFraction - cost / rate;
    const spareCapacityMargin = 1 - a.cardFraction - spareCapacityCost / rate;
    const scaleOutMargin = 1 - a.cardFraction - scaleOutCost / rate;
    return { rate, margin, meets90: margin >= goals.contributionMargin,
      spareCapacityMargin, spareCapacityMeets90: spareCapacityMargin >= goals.contributionMargin,
      scaleOutMargin, scaleOutMeets90: scaleOutMargin >= goals.contributionMargin };
  });
  return { extraNodes, fixed, transfer, objects, spareCapacityCost, scaleOutCost, cost, cent: cost <= goals.operationsPerMillionUsd, margins };
};
