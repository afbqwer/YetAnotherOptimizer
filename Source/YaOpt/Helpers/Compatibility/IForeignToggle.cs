namespace YaOpt.Helpers
{
	/// <summary>
	/// Minimal view of another mod's per-feature switch. A foreign mod only qualifies when its switch
	/// can be read and written safely by reflection; nothing here assumes a patch registry exists.
	/// </summary>
	/// <remarks>
	/// <see cref="Surgical"/> is the deciding property for automatic conflict resolution: it is true only when
	/// the switch drives that one capability and nothing else. A field that gates several features is
	/// not surgical, because turning it off costs the player unrelated optimizations.
	/// </remarks>
	internal interface IForeignToggle
	{
		/// <summary>Package id of the foreign mod, used for logging and presence checks.</summary>
		string ModId { get; }

		/// <summary>Stable object that exposes the settings instance, or null when it is absent.</summary>
		bool IsPresent { get; }

		/// <summary>Reads one switch. Returns false when the field is missing or not a bool.</summary>
		bool TryReadOn(string field, out bool on);

		/// <summary>
		/// Reads the element count of a list field. Used only to report how many of the foreign mod's own
		/// parallel paths it has demoted; a missing field answers false rather than throwing.
		/// </summary>
		bool TryReadListCount(string field, out int count);

		/// <summary>Writes false. Only called for surgical fields, on the main thread.</summary>
		bool TrySetOff(string field);

		/// <summary>Writes the foreign settings file. Only called on the main thread outside Scribe.</summary>
		bool TryPersist();
	}
}
