'use strict';
// Errors that cross the shell boundary. The renderer receives only { code, message,
// retryAfterSeconds? } — never stack traces, URLs or tokens.

class ShellError extends Error {
  constructor(code, message, retryAfterSeconds) {
    super(message);
    this.code = code;
    if (Number.isFinite(retryAfterSeconds) && retryAfterSeconds >= 0) this.retryAfterSeconds = retryAfterSeconds;
  }
}

const GENERIC_MESSAGE = 'Something went wrong. Please try again.';

function toPlainError(error) {
  if (error instanceof ShellError) {
    const plain = { code: error.code, message: error.message };
    if (error.retryAfterSeconds !== undefined) plain.retryAfterSeconds = error.retryAfterSeconds;
    return plain;
  }
  return { code: 'internal', message: GENERIC_MESSAGE };
}

module.exports = { ShellError, toPlainError };
