/**
 * Thin wrapper around localStorage so IoTSharp can keep its own namespace.
 */
export const Local = {
	setKey(key: string) {
		// @ts-ignore
		// Prefix persisted keys to avoid collisions across sibling apps.
		return `${__IOTSHARP_APP_ID__}:${key}`;
	},
	set<T>(key: string, val: T) {
		window.localStorage.setItem(Local.setKey(key), JSON.stringify(val));
	},
	get(key: string) {
		let json = <string>window.localStorage.getItem(Local.setKey(key));
		return JSON.parse(json);
	},
	remove(key: string) {
		window.localStorage.removeItem(Local.setKey(key));
	},
	clear() {
		window.localStorage.clear();
	},
};

/**
 * Session-scoped storage that keeps auth and transient UI state together.
 */
export const Session = {
	set<T>(key: string, val: T) {
		window.sessionStorage.setItem(Local.setKey(key), JSON.stringify(val));
	},
	get(key: string) {
		let json = <string>window.sessionStorage.getItem(Local.setKey(key));
		return JSON.parse(json);
	},
	remove(key: string) {
		window.sessionStorage.removeItem(Local.setKey(key));
	},
	clear() {
		window.sessionStorage.clear();
	},
};
