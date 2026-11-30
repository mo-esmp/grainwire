// Where the test run puts the two samples. The ports are the run's own, so a sample that a developer has running on
// its usual port is left alone, and so is the chess sample's own browser test (5210 and 5211).

/** One sample: its server, and the Blazor client served from another origin, as the sample's README runs it. */
export interface Site {
  /** The address of the Blazor client's pages. */
  readonly client: string;
  /** The server's HTTP address. */
  readonly server: string;
  /** The server's GrainWire endpoint. */
  readonly mqtt: string;
  /** The Orleans ports of the server's silo. */
  readonly siloPort: number;
  readonly gatewayPort: number;
}

function site(clientPort: number, serverPort: number, siloPort: number, gatewayPort: number): Site {
  return {
    client: `http://127.0.0.1:${clientPort}`,
    server: `http://127.0.0.1:${serverPort}`,
    mqtt: `ws://127.0.0.1:${serverPort}/mqtt`,
    siloPort,
    gatewayPort,
  };
}

export const chess: Site = site(5222, 5220, 11521, 30521);
export const chat: Site = site(5232, 5230, 11531, 30531);
