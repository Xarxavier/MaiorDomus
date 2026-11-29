import { describe, expect, it } from 'vitest';
import { installCommand, installCommandWithToken, powerShellLiteral } from '../src/lib/install';

const origin = 'https://maiordomus.example.com';

describe('installCommand', () => {
  it('pipes the server installer into iex', () => {
    expect(installCommand(origin)).toBe('irm https://maiordomus.example.com/install.ps1 | iex');
  });
});

describe('installCommandWithToken', () => {
  it('invokes the installer as a script block with the token', () => {
    expect(installCommandWithToken(origin, 'mdt_abc123')).toBe(
      "& ([scriptblock]::Create((irm https://maiordomus.example.com/install.ps1))) -Token 'mdt_abc123'",
    );
  });
});

describe('powerShellLiteral', () => {
  it('doubles single quotes, including typographic ones', () => {
    expect(powerShellLiteral("a'b’c")).toBe("'a''b’’c'");
  });

  it('leaves $ and backticks unexpanded inside single quotes', () => {
    expect(powerShellLiteral('$x`y')).toBe("'$x`y'");
  });
});
