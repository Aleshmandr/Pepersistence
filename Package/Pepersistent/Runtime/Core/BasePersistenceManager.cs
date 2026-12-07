using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Pepersistence
{
    public abstract class BasePersistenceManager<T> where T : ISaveData, new()
    {
        protected readonly JsonSerializerSettings SerializerSettings;
        private readonly List<ISavable<T>> savableObjects;
        private readonly ISaveSource saveSource;
        private IReadOnlyList<ISaveDataMigration> migrations;
        private T saveData;
        private bool isSaveSuspended;

        public bool IsLoaded { get; private set; }

        /// <summary>
        /// Raised after a save object was passed to the save source, with that save object. It is the place to copy
        /// the save elsewhere, for example to a cloud storage.
        /// </summary>
        public event Action<SaveObject> Saved;

        public BasePersistenceManager(ISaveSource saveSource)
        {
            this.saveSource = saveSource;
            savableObjects = new List<ISavable<T>>();

            SerializerSettings = new JsonSerializerSettings
            {
                Error = (sender, args) =>
                {
                    Debug.LogError($"Save load error at path '{args.ErrorContext.Path}': {args.ErrorContext.Error.Message}");
                    args.ErrorContext.Handled = true;
                }
            };
        }

        public void Register(ISavable<T> savable)
        {
            savableObjects.Add(savable);
        }

        public void InitializeMigration(IReadOnlyList<ISaveDataMigration> migrations)
        {
            this.migrations = migrations;
        }

        public void Save()
        {
            if (!IsLoaded)
            {
                Debug.LogWarning("Skip a save. Save method must be called after Load to prevent progress loss.");
                return;
            }

            if (isSaveSuspended)
            {
                Debug.LogWarning("Skip a save. An imported save must be loaded first.");
                return;
            }

            for (int i = 0; i < savableObjects.Count; i++)
            {
                savableObjects[i].Save(ref saveData);
            }

            var saveObject = CreateSave(saveData);
            saveSource.Save(saveObject);
            Saved?.Invoke(saveObject);
        }

        public void Load()
        {
            isSaveSuspended = false;
            if (!TryLoadSaveData(saveSource.Load()))
            {
                // A save that exists but cannot be read must not be replaced by new data while a backup can be loaded.
                var backup = saveSource is IRecoverableSaveSource recoverableSource ? recoverableSource.RecoverFromBackup() : null;
                if (backup == null || !TryLoadSaveData(backup))
                {
                    Debug.LogError("Unable to load a save object, create the new one.");
                    saveData = new T();
                }
            }

            for (int i = 0; i < savableObjects.Count; i++)
            {
                savableObjects[i].Load(saveData);
            }

            IsLoaded = true;
        }

        /// <summary>
        /// Returns the save object the save source holds without loading it, or null when there is no save.
        /// </summary>
        public SaveObject PeekSave()
        {
            return saveSource.Load();
        }

        /// <summary>
        /// Reads the data of a save object the way Load does (migrations, validation), without loading it into the
        /// registered objects. The save object itself is not changed. Use it to inspect a save from another place,
        /// for example to compare a cloud save with the local one.
        /// </summary>
        public bool TryRead(SaveObject saveObject, out T data)
        {
            data = default;
            if (saveObject == null)
            {
                return false;
            }

            var copy = new SaveObject
            {
                Data = saveObject.Data,
                Version = saveObject.Version,
                Date = saveObject.Date
            };
            return TryReadSaveData(copy, out data);
        }

        /// <summary>
        /// Returns true when a save object was written by a build newer than the running one. Such a save may hold
        /// data this build cannot read, so it must be neither loaded nor replaced by the save of this build.
        /// </summary>
        public bool IsFromNewerBuild(SaveObject saveObject)
        {
            return saveObject != null
                   && Version.TryParse(saveObject.Version, out Version saveVersion)
                   && Version.TryParse(Application.version, out Version buildVersion)
                   && saveVersion > buildVersion;
        }

        /// <summary>
        /// Returns a save object with the given data, written the way Save writes it. Together with TryRead it lets
        /// a save from another place be changed before Import, for example to keep the settings of this device.
        /// </summary>
        public SaveObject CreateSave(T data)
        {
            return new SaveObject
            {
                Data = JsonConvert.SerializeObject(data, SerializerSettings),
                Version = Application.version,
                Date = DateTime.Now.ToString(CultureInfo.InvariantCulture)
            };
        }

        /// <summary>
        /// Replaces the save in the save source by a save from another place, for example a cloud storage. Returns
        /// false and changes nothing when the save cannot be read. The data in memory is not saved anymore until
        /// Load is called, so it cannot replace the imported save: call Load or restart the game after an import.
        /// </summary>
        public bool Import(SaveObject saveObject)
        {
            if (!TryRead(saveObject, out _))
            {
                Debug.LogError("Unable to import a save object: its data cannot be read.");
                return false;
            }

            isSaveSuspended = true;
            saveSource.Save(saveObject);
            return true;
        }

        private SaveObject Migrate(SaveObject saveObject)
        {
            if (migrations == null || saveObject == null || string.IsNullOrEmpty(saveObject.Data))
            {
                return saveObject;
            }

            // A build older than a migration must not apply it: the save is written back with the build's version, so
            // the migration would run again on every launch. An unparsable build version keeps the old behavior.
            Version.TryParse(Application.version, out Version buildVersion);

            foreach (var migration in migrations)
            {
                try
                {
                    Version version = Version.Parse(saveObject.Version);
                    Version migrateToVersion = Version.Parse(migration.MigrateToVersion);
                    if (version >= migrateToVersion)
                    {
                        continue;
                    }

                    if (buildVersion != null && migrateToVersion > buildVersion)
                    {
                        Debug.Log($"Migration {version} -> {migrateToVersion} skipped: the build version is {buildVersion}");
                        continue;
                    }

                    saveObject.Data = migration.Migrate(saveObject.Data);
                    saveObject.Version = migration.MigrateToVersion;
                    Debug.Log($"Migration {version} -> {migrateToVersion} performed");
                }
                catch (Exception e)
                {
                    Debug.LogError($"Migration error {migration}: {e}");
                }
            }

            return saveObject;
        }

        // Returns false when a save exists, but its data cannot be loaded.
        private bool TryLoadSaveData(SaveObject saveObject)
        {
            if (saveObject == null)
            {
                saveData = new T();
                return true;
            }

            if (!TryReadSaveData(saveObject, out T data))
            {
                return false;
            }

            saveData = data;
            return true;
        }

        // Migrates the given save object in place and reads its data.
        private bool TryReadSaveData(SaveObject saveObject, out T data)
        {
            data = default;
            if (string.IsNullOrEmpty(saveObject.Data))
            {
                return false;
            }

            saveObject = Migrate(saveObject);
            if (!IsWellFormedJson(saveObject.Data))
            {
                return false;
            }

            try
            {
                var readData = JsonConvert.DeserializeObject<T>(saveObject.Data, SerializerSettings);
                if (readData == null)
                {
                    return false;
                }

                data = readData;
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError($"Unable to load a save object. ({e.Message})");
                return false;
            }
        }

        // The tolerant serializer settings skip member errors and turn truncated JSON into partial data, so the
        // syntax is validated separately: damaged text must be recovered from a backup, not loaded partially.
        private static bool IsWellFormedJson(string json)
        {
            try
            {
                JToken.Parse(json);
                return true;
            }
            catch (JsonReaderException e)
            {
                Debug.LogError($"Save data is not valid JSON ({e.Message}).");
                return false;
            }
        }
    }
}