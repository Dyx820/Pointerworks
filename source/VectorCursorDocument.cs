using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

public sealed class VectorCursorNode
{
    public string Id { get; internal set; }
    public double X { get; internal set; }
    public double Y { get; internal set; }
    public string LayerId { get; internal set; }
    public bool Locked { get; internal set; }
    public double ComponentRotation { get; internal set; }
    public bool IsControlHandle { get; internal set; }
}

public sealed class VectorCursorLayer
{
    public string Id { get; internal set; }
    public string Name { get; internal set; }
    public bool Visible { get; internal set; }
    public bool Locked { get; internal set; }

    public override string ToString() { return Name; }
}

public sealed class VectorCursorParameter
{
    public string Key { get; internal set; }
    public double Value { get; internal set; }
    public double Minimum { get; internal set; }
    public double Maximum { get; internal set; }
    public double Increment { get; internal set; }
    public int DecimalPlaces { get; internal set; }
    public bool Locked { get; internal set; }
}

// Stores geometry edits and layer state with the vector catalog. Palette values
// stay in CursorPreferences so recoloring never changes the reusable templates.
public sealed class VectorCursorDocument
{
    private const int Schema = 2;
    internal const string PreviousDefaultFingerprint = "2bf6aa4459f0e215426a2f5598bfb2ae42fecd373c3deb9ce50febccca583d34";
    internal const string PreviousResourceFingerprint = "7e03d442860d69925bcfa60adaa885781ecba5d570499eeb5aaabf4f96cc2b2c";
    private readonly JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
    private readonly string catalogPath;
    private readonly string stylesJson;
    private readonly string userPath;
    private readonly string baseFingerprint;
    private readonly Dictionary<string, object> sourceCatalog;
    private readonly Dictionary<string, object> previousCatalog;
    private Dictionary<string, Tuple<string, string>> previousAssets;
    private string previousStylesJson;
    private Tuple<string, string> previousReference;
    private readonly Stack<string> undo = new Stack<string>();
    private readonly Stack<string> redo = new Stack<string>();
    private Dictionary<string, object> root;
    private Dictionary<string, object> editor;
    private VectorCursorRenderer renderer;
    private string transactionStart;
    private bool userDocumentInvalid;

    internal static string UserPathOverride { get; set; }
    internal static string VersionedRootOverride { get; set; }

    public static string DefaultUserPath
    {
        get
        {
            if (!String.IsNullOrWhiteSpace(UserPathOverride)) return UserPathOverride;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "CodexCursorMelodyPink", "vector-document.json");
        }
    }

    public string SourceFingerprint { get { return baseFingerprint; } }
    internal string SourceAssetRoot { get { return Path.GetDirectoryName(Path.GetDirectoryName(catalogPath)); } }

    public VectorCursorRenderer Renderer { get { return renderer; } }
    public bool IsEdited { get { return HasCustomization(root); } }
    public bool HasUserDocument { get { return File.Exists(userPath); } }
    internal bool UsesSourceShape(string role) { return renderer.MatchesSourceShape(role, baseFingerprint); }

    // An unedited document intentionally reports the source catalog fingerprint.
    // That lets the existing profile builder keep using the base asset path.
    public string Fingerprint { get { return IsEdited ? Sha256(Encoding.UTF8.GetBytes(Serialize(root))) : baseFingerprint; } }

    public VectorCursorDocument(string catalogPath, string stylesPath, string userDocumentPath)
        : this(catalogPath, stylesPath, userDocumentPath, false)
    {
    }

    internal static VectorCursorDocument OpenDraft(string catalogPath, string stylesPath, string userDocumentPath)
    {
        return new VectorCursorDocument(catalogPath, stylesPath, userDocumentPath, true);
    }

    private VectorCursorDocument(string catalogPath, string stylesPath, string userDocumentPath, bool upgradeDraftDefaults)
    {
        if (String.IsNullOrWhiteSpace(catalogPath)) throw new ArgumentException("A source catalog is required.", "catalogPath");
        if (String.IsNullOrWhiteSpace(stylesPath)) throw new ArgumentException("A render-style catalog is required.", "stylesPath");
        if (String.IsNullOrWhiteSpace(userDocumentPath)) throw new ArgumentException("A user document path is required.", "userDocumentPath");

        this.catalogPath = Path.GetFullPath(catalogPath);
        stylesJson = File.ReadAllText(Path.GetFullPath(stylesPath));
        userPath = Path.GetFullPath(userDocumentPath);
        byte[] catalogBytes = File.ReadAllBytes(this.catalogPath);
        baseFingerprint = Sha256(catalogBytes);

        Dictionary<string, object> source = Read(this.catalogPath);
        Validate(source);
        sourceCatalog = Deserialize(Serialize(source));
        if (baseFingerprint != PreviousDefaultFingerprint)
        {
            string previousPath = Path.Combine(Path.GetDirectoryName(this.catalogPath), "cursor-vectors.previous.json");
            if (!File.Exists(previousPath)) previousPath = Path.Combine(SourceAssetRoot, "revisions", PreviousDefaultFingerprint, "source", "cursor-vectors.json");
            if (File.Exists(previousPath))
            {
                byte[] previousBytes = File.ReadAllBytes(previousPath);
                if (Sha256(previousBytes) == PreviousDefaultFingerprint)
                    previousCatalog = Deserialize(Encoding.UTF8.GetString(previousBytes));
            }
        }
        VectorCursorRenderer.FromJson(Serialize(source), stylesJson);
        root = source;

        if (File.Exists(userPath))
        {
            try
            {
                Dictionary<string, object> saved = Read(userPath);
                Validate(saved);
                VectorCursorRenderer.FromJson(Serialize(saved), stylesJson);
                root = saved;
            }
            catch (Exception error)
            {
                if (!IsInvalidUserDocument(error)) throw;
                // Keep the damaged file for recovery; use the bundled catalog in memory.
                root = source;
                userDocumentInvalid = true;
            }
        }

        // Optional bundle-read errors are not corrupt user-document errors.
        if (upgradeDraftDefaults && !Object.ReferenceEquals(root, source)) UpgradeUnmodifiedDraft(root);
        editor = GetOrCreateEditor(root);
        renderer = BuildRenderer();
    }

    private void UpgradeUnmodifiedDraft(Dictionary<string, object> saved)
    {
        // Only this known default revision can be upgraded. Never infer that a
        // user's custom geometry is obsolete, and never migrate applied snapshots.
        string previousPath = Path.Combine(Path.GetDirectoryName(catalogPath), "cursor-vectors.previous.json");
        if (!File.Exists(previousPath)) return;
        byte[] previousBytes = File.ReadAllBytes(previousPath);
        if (Sha256(previousBytes) != PreviousDefaultFingerprint) return;
        Dictionary<string, object> previous = Deserialize(Encoding.UTF8.GetString(previousBytes));
        if (CoreJson(saved) != CoreJson(previous)) return;
        root = Deserialize(Serialize(sourceCatalog));
        object savedEditor;
        if (saved.TryGetValue("editor", out savedEditor)) root["editor"] = savedEditor;
        // Opening a draft does not save it or write an applied fingerprint.
    }

    public IList<VectorCursorNode> GetNodes(string role)
    {
        Dictionary<string, object> definition = FindRole(role);
        var nodes = new List<VectorCursorNode>();
        IList<VectorCursorLayer> layers = GetLayers(role);
        WalkLayers(role, Array(definition["layers"]), role, nodes,
            layers, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);
        return nodes;
    }

    public IList<VectorCursorLayer> GetLayers(string role)
    {
        Dictionary<string, object> definition = FindRole(role);
        var layers = new List<VectorCursorLayer>();
        CollectLayers(role, Array(definition["layers"]), role, layers,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        return layers;
    }

    public IList<VectorCursorParameter> GetLayerParameters(string role, string layerId)
    {
        FindRole(role);
        Dictionary<string, object> layer = FindLayer(role, layerId);
        object kind;
        if (!layer.TryGetValue("kind", out kind)) return new List<VectorCursorParameter>();
        bool locked = GetLayers(role).Any(layerInfo => layerInfo.Locked && IsAncestorLayer(layerInfo.Id, layerId));
        if (Text(kind) != "spinner")
        {
            var primitiveParameters = new List<VectorCursorParameter>();
            if (Text(kind) != "line" && Text(kind) != "polygon" && Text(kind) != "ellipse" && Text(kind) != "path")
                return primitiveParameters;
            foreach (string key in new[] { "width", "strokeWidth", "cornerRadius" })
            {
                if (!layer.ContainsKey(key) || (key == "width" && layer.ContainsKey("strokeWidth"))) continue;
                if (key == "cornerRadius" && Text(kind) != "polygon" && Text(kind) != "path") continue;
                primitiveParameters.Add(new VectorCursorParameter { Key = key, Value = NumberOr(layer, key, 0),
                    Minimum = key == "cornerRadius" ? 0 : 0.1, Maximum = 64,
                    Increment = 0.1, DecimalPlaces = 2, Locked = locked });
            }
            return primitiveParameters;
        }
        string[] keys = { "innerRadius", "outerRadius", "count", "width", "alphaStart", "alphaEnd" };
        double[] minimum = { 0, 0.1, 2, 0.1, 0, 0 };
        double[] maximum = { 64, 64, 64, 16, 255, 255 };
        double[] increment = { 0.1, 0.1, 1, 0.1, 1, 1 };
        int[] decimals = { 2, 2, 0, 2, 0, 0 };
        var result = new List<VectorCursorParameter>();
        for (int i = 0; i < keys.Length; i++) result.Add(new VectorCursorParameter { Key = keys[i], Value = NumberOr(layer, keys[i], 0), Minimum = minimum[i], Maximum = maximum[i], Increment = increment[i], DecimalPlaces = decimals[i], Locked = locked });
        return result;
    }

    public void SetLayerParameter(string role, string layerId, string key, double value)
    {
        IList<VectorCursorParameter> parameters = GetLayerParameters(role, layerId);
        VectorCursorParameter parameter = parameters.FirstOrDefault(item => item.Key == key);
        if (parameter == null) throw new ArgumentException("Unknown or unsupported layer parameter.", "key");
        if (!IsFinite(value) || value < parameter.Minimum || value > parameter.Maximum
            || (parameter.DecimalPlaces == 0 && value != Math.Truncate(value)))
            throw new ArgumentException("Layer parameter value is outside its allowed range.", "value");
        if (parameter.Locked) throw new InvalidOperationException("The layer belongs to a locked layer.");
        Dictionary<string, object> layer = FindLayer(role, layerId);
        if ((key == "innerRadius" && value >= NumberOr(layer, "outerRadius", 0))
            || (key == "outerRadius" && value <= NumberOr(layer, "innerRadius", 0)))
            throw new ArgumentException("Spinner innerRadius must be less than outerRadius.", "value");
        if (Math.Abs(parameter.Value - value) < 0.0000001) return;
        string before = GetJson();
        layer[key] = value;
        try { renderer = BuildRenderer(); }
        catch { Restore(before); throw; }
        if (transactionStart == null) { PushUndo(before); redo.Clear(); }
    }

    public double[] GetScaleOrigin(string role)
    {
        return Numbers(FindRole(role)["scaleOrigin"]);
    }

    public double[] GetHotspot(string role)
    {
        return Numbers(FindRole(role)["hotspot"]);
    }

    public double GetRoleRotation(string role)
    {
        return NumberOr(FindRole(role), "rotation", 0);
    }

    public string AddCustomPrimitive(string role, string kind, IDictionary<string, object> geometry)
    {
        if (kind != "path" && kind != "ellipse" || geometry == null) throw new ArgumentException("Only path and ellipse primitives are supported.");
        Dictionary<string, object> definition = FindRole(role); object[] layers = Array(definition["layers"]);
        var layer = new Dictionary<string, object>(StringComparer.Ordinal) { { "kind", kind } };
        foreach (KeyValuePair<string, object> item in geometry) { if (item.Key == "kind" || item.Key == "editorId") throw new ArgumentException("Geometry contains a reserved key."); layer[item.Key] = item.Value; }
        ValidateCustomGeometry(kind, layer);
        string before = GetJson(); string editorId = "primitive-" + NextCustomId(); layer["editorId"] = editorId;
        object[] updated = new object[layers.Length + 1]; System.Array.Copy(layers, updated, layers.Length); updated[layers.Length] = layer; definition["layers"] = updated;
        try { renderer = BuildRenderer(); }
        catch
        {
            Restore(before);
            throw;
        }
        if (transactionStart == null) { PushUndo(before); redo.Clear(); }
        return role + "/custom-" + editorId;
    }

    public void RemoveCustomPrimitive(string role, string editorId)
    {
        Dictionary<string, object> definition = FindRole(role); object[] layers = Array(definition["layers"]); int found = -1;
        for (int i = 0; i < layers.Length; i++) { Dictionary<string, object> layer = Dictionary(layers[i]); if (layer.ContainsKey("editorId") && Text(layer["editorId"]) == editorId) { found = i; break; } }
        if (found < 0) throw new ArgumentException("Only a user-added primitive can be removed.", "editorId");
        PushUndoIfNotEditing(); definition["layers"] = layers.Where((v, i) => i != found).ToArray();
        Dictionary<string, object> metadata = Dictionary(editor["layers"]);
        metadata.Remove(role + "/custom-" + editorId);
        renderer = BuildRenderer();
    }

    private string NextCustomId()
    { object value; int n = editor.TryGetValue("nextPrimitiveId", out value) ? Convert.ToInt32(value) : 1; editor["nextPrimitiveId"] = n + 1; return n.ToString("D4"); }
    private static void ValidateCustomGeometry(string kind, Dictionary<string, object> layer)
    {
        if (layer.ContainsKey("strokeWidth")) RequirePositiveFinite(layer["strokeWidth"], "strokeWidth", 64);
        if (layer.ContainsKey("width")) RequirePositiveFinite(layer["width"], "width", 64);
        if (layer.ContainsKey("lineCap") && Text(layer["lineCap"]) != "round"
            && Text(layer["lineCap"]) != "square" && Text(layer["lineCap"]) != "butt")
            throw new ArgumentException("lineCap must be round, square, or butt.");
        if (layer.ContainsKey("cornerRadius")) RequireNonNegativeFinite(layer["cornerRadius"], "cornerRadius", 64);
        if (kind == "ellipse")
        {
            if (!layer.ContainsKey("bounds")) throw new ArgumentException("Ellipse bounds must be ordered finite coordinates between -64 and 64.");
            double[] bounds;
            try { bounds = Numbers(layer["bounds"]); }
            catch (InvalidDataException error) { throw new ArgumentException("Ellipse bounds must contain four numbers.", error); }
            catch (FormatException error) { throw new ArgumentException("Ellipse bounds must contain four numbers.", error); }
            catch (InvalidCastException error) { throw new ArgumentException("Ellipse bounds must contain four numbers.", error); }
            catch (OverflowException error) { throw new ArgumentException("Ellipse bounds must contain four numbers.", error); }
            if (bounds.Length != 4 || bounds.Any(value => !IsFinite(value) || value < -64 || value > 64)
                || bounds[2] <= bounds[0] || bounds[3] <= bounds[1])
                throw new ArgumentException("Ellipse bounds must be ordered finite coordinates between -64 and 64.");
            return;
        }

        if (!layer.ContainsKey("commands")) throw new ArgumentException("Path commands are required.");
        object[] commands;
        try { commands = Array(layer["commands"]); }
        catch (InvalidDataException error) { throw new ArgumentException("Path commands must be an array.", error); }
        if (commands.Length == 0) throw new ArgumentException("Path commands are required.");
        bool hasCurrentPoint = false;
        foreach (object item in commands)
        {
            object[] command;
            try { command = Array(item); }
            catch (InvalidDataException error) { throw new ArgumentException("Each path command must be an array.", error); }
            if (command.Length == 0) throw new ArgumentException("Path commands must not be empty.");
            string op = Text(command[0]);
            int coordinateCount = op == "M" || op == "L" ? 2 : op == "Q" ? 4 : op == "C" ? 6 : op == "Z" ? 0 : -1;
            if (coordinateCount < 0 || command.Length != coordinateCount + 1)
                throw new ArgumentException("Path commands must use M, L, Q, C, or Z with the correct coordinates.");
            if (op != "M" && !hasCurrentPoint)
                throw new ArgumentException("A path must begin with a move command.");
            for (int i = 1; i < command.Length; i++)
            {
                double coordinate;
                try { coordinate = Convert.ToDouble(command[i], System.Globalization.CultureInfo.InvariantCulture); }
                catch (FormatException error) { throw new ArgumentException("Path coordinates must be finite numbers.", error); }
                catch (InvalidCastException error) { throw new ArgumentException("Path coordinates must be finite numbers.", error); }
                catch (OverflowException error) { throw new ArgumentException("Path coordinates must be finite numbers.", error); }
                if (!IsFinite(coordinate) || coordinate < -64 || coordinate > 64)
                    throw new ArgumentException("Path coordinates must be finite and between -64 and 64.");
            }
            if (op == "M") hasCurrentPoint = true;
        }
    }

    private static void RequirePositiveFinite(object value, string name, double maximum)
    {
        double number;
        try { number = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture); }
        catch (FormatException error) { throw new ArgumentException(name + " must be a positive finite number.", error); }
        catch (InvalidCastException error) { throw new ArgumentException(name + " must be a positive finite number.", error); }
        catch (OverflowException error) { throw new ArgumentException(name + " must be a positive finite number.", error); }
        if (!IsFinite(number) || number <= 0 || number > maximum)
            throw new ArgumentException(name + " must be positive and no greater than " + maximum + ".");
    }

    private static void RequireNonNegativeFinite(object value, string name, double maximum)
    {
        double number;
        try { number = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture); }
        catch (FormatException error) { throw new ArgumentException(name + " must be a finite non-negative number.", error); }
        catch (InvalidCastException error) { throw new ArgumentException(name + " must be a finite non-negative number.", error); }
        catch (OverflowException error) { throw new ArgumentException(name + " must be a finite non-negative number.", error); }
        if (!IsFinite(number) || number < 0 || number > maximum)
            throw new ArgumentException(name + " must be between zero and " + maximum + ".");
    }

    private static bool IsFinite(double value) { return !Double.IsNaN(value) && !Double.IsInfinity(value); }

    public void SetNode(string role, string id, double x, double y)
    {
        if (Double.IsNaN(x) || Double.IsInfinity(x) || Double.IsNaN(y) || Double.IsInfinity(y))
            throw new ArgumentOutOfRangeException("x", "Node coordinates must be finite.");

        VectorCursorNode node = GetNodes(role).FirstOrDefault(candidate => candidate.Id == id);
        if (node == null) throw new ArgumentException("Unknown vector node.", "id");
        if (node.Locked) throw new InvalidOperationException("The node belongs to a locked layer.");

        x = Math.Max(-64, Math.Min(64, x));
        y = Math.Max(-64, Math.Min(64, y));
        if (Math.Abs(node.X - x) < 0.000001 && Math.Abs(node.Y - y) < 0.000001) return;

        PushUndoIfNotEditing();
        bool changed = SetNodeInLayers(Array(FindRole(role)["layers"]), role, id, x, y,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (!changed) throw new ArgumentException("Unknown vector node.", "id");

        renderer = BuildRenderer();
    }

    public void SetLayerVisible(string role, string id, bool visible)
    {
        SetLayerState(role, id, "visible", visible);
    }

    public void SetLayerLocked(string role, string id, bool locked)
    {
        SetLayerState(role, id, "locked", locked);
    }

    public string GetJson() { return Serialize(root); }
    public bool CanUndo { get { return undo.Count > 0 && transactionStart == null; } }
    public bool CanRedo { get { return redo.Count > 0 && transactionStart == null; } }

    public void Save()
    {
        if (transactionStart != null) throw new InvalidOperationException("Finish the current edit before saving.");
        if (userDocumentInvalid && !IsEdited) return;
        if (userDocumentInvalid && File.Exists(userPath))
        {
            string backup = userPath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss")
                + "-" + Guid.NewGuid().ToString("N") + ".json";
            File.Copy(userPath, backup, false);
        }
        WriteAtomically(userPath, GetJson());
        userDocumentInvalid = false;
    }

    public void SaveVersionedSnapshot()
    {
        if (transactionStart != null) throw new InvalidOperationException("Finish the current edit before saving.");
        if (!IsEdited) return;
        string fingerprint = Fingerprint;
        if (String.Equals(fingerprint, baseFingerprint, StringComparison.Ordinal)) return;
        string path = VersionedUserPath(fingerprint);
        string contents = GetJson();
        if (File.Exists(path))
        {
            if (!String.Equals(File.ReadAllText(path), contents, StringComparison.Ordinal))
                throw new InvalidDataException("A saved vector snapshot does not match its fingerprint.");
            return;
        }
        WriteAtomically(path, contents);
    }

    internal static string VersionedUserPath(string fingerprint)
    {
        string root = String.IsNullOrWhiteSpace(VersionedRootOverride)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "CodexCursorMelodyPink", "vector-documents")
            : VersionedRootOverride;
        if (String.IsNullOrEmpty(fingerprint)) return Path.Combine(root, "base.json");
        if (fingerprint.Length != 64) throw new ArgumentException("Invalid vector fingerprint.", "fingerprint");
        for (int index = 0; index < fingerprint.Length; index++)
        {
            char value = fingerprint[index];
            if (!((value >= '0' && value <= '9') || (value >= 'a' && value <= 'f') || (value >= 'A' && value <= 'F')))
                throw new ArgumentException("Invalid vector fingerprint.", "fingerprint");
        }
        return Path.Combine(root, fingerprint.ToLowerInvariant() + ".json");
    }

    public void Undo()
    {
        EnsureNoTransaction();
        if (!CanUndo) return;
        redo.Push(GetJson());
        Restore(undo.Pop());
    }

    public void Redo()
    {
        EnsureNoTransaction();
        if (!CanRedo) return;
        undo.Push(GetJson());
        Restore(redo.Pop());
    }

    public void BeginEdit()
    {
        if (transactionStart != null) throw new InvalidOperationException("An edit transaction is already active.");
        transactionStart = GetJson();
    }

    public void CommitEdit()
    {
        if (transactionStart == null) throw new InvalidOperationException("There is no active edit transaction.");
        string before = transactionStart;
        transactionStart = null;
        if (String.Equals(before, GetJson(), StringComparison.Ordinal)) return;
        PushUndo(before);
        redo.Clear();
    }

    public void CancelEdit()
    {
        if (transactionStart == null) throw new InvalidOperationException("There is no active edit transaction.");
        string before = transactionStart;
        transactionStart = null;
        Restore(before);
    }

    private void SetLayerState(string role, string id, string key, bool value)
    {
        VectorCursorLayer target = GetLayers(role).FirstOrDefault(candidate => String.Equals(candidate.Id, id, StringComparison.Ordinal));
        if (target == null) throw new ArgumentException("Unknown vector layer.", "id");

        Tuple<string, bool, bool> current = ReadLayerMeta(id, target.Name);
        bool oldValue = key == "visible" ? current.Item2 : current.Item3;
        if (oldValue == value) return;

        PushUndoIfNotEditing();
        Dictionary<string, object> metadata = Dictionary(editor["layers"]);
        Dictionary<string, object> layer;
        object stored;
        if (!metadata.TryGetValue(id, out stored))
        {
            layer = new Dictionary<string, object>
            {
                { "name", current.Item1 }, { "visible", current.Item2 }, { "locked", current.Item3 }
            };
            metadata[id] = layer;
        }
        else layer = Dictionary(stored);

        layer[key] = value;
        if (Bool(layer["visible"]) && !Bool(layer["locked"])) metadata.Remove(id);
        renderer = BuildRenderer();
    }

    private void CollectLayers(string role, object[] layers, string prefix, List<VectorCursorLayer> output,
        HashSet<string> componentStack)
    {
        for (int index = 0; index < layers.Length; index++)
        {
            Dictionary<string, object> layer = Dictionary(layers[index]);
            string id = LayerIdentity(prefix, index, layer);
            string component = layer.ContainsKey("use") ? Text(layer["use"]) : null;
            string name = (index + 1).ToString("00") + "  "
                + (component == null ? PrimitiveName(Text(layer["kind"])) : "组件 · " + component);
            Tuple<string, bool, bool> state = ReadLayerMeta(id, name);
            output.Add(new VectorCursorLayer
            {
                Id = id,
                Name = state.Item1,
                Visible = state.Item2,
                Locked = state.Item3
            });

            if (component == null || !componentStack.Add(component)) continue;
            object definition;
            if (Dictionary(root["components"]).TryGetValue(component, out definition))
                CollectLayers(role, Array(definition), id + "/component-" + component, output, componentStack);
            componentStack.Remove(component);
        }
    }

    private Dictionary<string, object> FindLayer(string role, string layerId)
    {
        Dictionary<string, object> definition = FindRole(role);
        Dictionary<string, object> found = FindLayerIn(Array(definition["layers"]), role, layerId,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (found == null) throw new ArgumentException("Unknown vector layer.", "layerId");
        return found;
    }

    private Dictionary<string, object> FindLayerIn(object[] layers, string prefix, string target,
        HashSet<string> componentStack)
    {
        for (int index = 0; index < layers.Length; index++)
        {
            Dictionary<string, object> layer = Dictionary(layers[index]);
            string id = LayerIdentity(prefix, index, layer);
            if (String.Equals(id, target, StringComparison.Ordinal)) return layer;
            if (!layer.ContainsKey("use")) continue;
            string component = Text(layer["use"]); object definition;
            if (!Dictionary(root["components"]).TryGetValue(component, out definition) || !componentStack.Add(component)) continue;
            Dictionary<string, object> found = FindLayerIn(Array(definition), id + "/component-" + component, target, componentStack);
            componentStack.Remove(component);
            if (found != null) return found;
        }
        return null;
    }

    private void WalkLayers(string role, object[] layers, string prefix, List<VectorCursorNode> nodes,
        IList<VectorCursorLayer> layerDefinitions, HashSet<string> componentStack, double rotation)
    {
        for (int index = 0; index < layers.Length; index++)
        {
            Dictionary<string, object> layer = Dictionary(layers[index]);
            string layerId = LayerIdentity(prefix, index, layer);
            if (layer.ContainsKey("points"))
                AddPointNodes(layerId, Array(layer["points"]), nodes, layerDefinitions, rotation);
            if (layer.ContainsKey("commands"))
                AddCommandNodes(layerId, Array(layer["commands"]), nodes, layerDefinitions, rotation);
            if (layer.ContainsKey("bounds"))
            { double[] bounds = Numbers(layer["bounds"]); object[] values = bounds.Cast<object>().ToArray(); for (int b = 0; b < 4; b += 2) nodes.Add(CreateNode(layerId + "/bounds/" + b, layerId, values, b, layerDefinitions, rotation, false)); }
            if (layer.ContainsKey("center"))
                nodes.Add(CreateNode(layerId + "/center", layerId, Numbers(layer["center"]).Cast<object>().ToArray(),
                    0, layerDefinitions, rotation, false));

            if (!layer.ContainsKey("use")) continue;
            string component = Text(layer["use"]);
            object definition;
            if (!Dictionary(root["components"]).TryGetValue(component, out definition) || !componentStack.Add(component)) continue;
            WalkLayers(role, Array(definition), layerId + "/component-" + component, nodes,
                layerDefinitions, componentStack, rotation + NumberOr(layer, "rotation", 0));
            componentStack.Remove(component);
        }
    }

    private void AddPointNodes(string layerId, object[] points, List<VectorCursorNode> nodes,
        IList<VectorCursorLayer> layers, double rotation)
    {
        for (int index = 0; index < points.Length; index++)
        {
            object[] point = Array(points[index]);
            nodes.Add(CreateNode(layerId + "/point/" + index, layerId, point, 0, layers, rotation, false));
        }
    }

    private void AddCommandNodes(string layerId, object[] commands, List<VectorCursorNode> nodes,
        IList<VectorCursorLayer> layers, double rotation)
    {
        for (int commandIndex = 0; commandIndex < commands.Length; commandIndex++)
        {
            object[] command = Array(commands[commandIndex]);
            string code = Text(command[0]);
            for (int coordinate = 1; coordinate + 1 < command.Length; coordinate += 2)
            {
                bool control = code == "C" && (coordinate == 1 || coordinate == 3);
                nodes.Add(CreateNode(layerId + "/command/" + commandIndex + "/" + coordinate,
                    layerId, command, coordinate, layers, rotation, control));
            }
        }
    }

    private VectorCursorNode CreateNode(string id, string layerId, object[] coordinates, int offset,
        IList<VectorCursorLayer> layers, double rotation, bool control)
    {
        return new VectorCursorNode
        {
            Id = id,
            X = Convert.ToDouble(coordinates[offset]),
            Y = Convert.ToDouble(coordinates[offset + 1]),
            LayerId = layerId,
            Locked = layers.Any(layer => layer.Locked && IsAncestorLayer(layer.Id, layerId)),
            ComponentRotation = rotation,
            IsControlHandle = control
        };
    }

    private bool SetNodeInLayers(object[] layers, string prefix, string target, double x, double y,
        HashSet<string> componentStack)
    {
        for (int index = 0; index < layers.Length; index++)
        {
            Dictionary<string, object> layer = Dictionary(layers[index]);
            string layerId = LayerIdentity(prefix, index, layer);
            if (layer.ContainsKey("points"))
            {
                object[] points = Array(layer["points"]);
                for (int pointIndex = 0; pointIndex < points.Length; pointIndex++)
                {
                    if (target != layerId + "/point/" + pointIndex) continue;
                    object[] point = Array(points[pointIndex]);
                    point[0] = x;
                    point[1] = y;
                    return true;
                }
            }
            if (layer.ContainsKey("commands"))
            {
                object[] commands = Array(layer["commands"]);
                for (int commandIndex = 0; commandIndex < commands.Length; commandIndex++)
                {
                    object[] command = Array(commands[commandIndex]);
                    for (int coordinate = 1; coordinate + 1 < command.Length; coordinate += 2)
                    {
                        if (target != layerId + "/command/" + commandIndex + "/" + coordinate) continue;
                        command[coordinate] = x;
                        command[coordinate + 1] = y;
                        return true;
                    }
                }
            }
            if (layer.ContainsKey("bounds"))
            { double[] bounds = Numbers(layer["bounds"]); for (int b = 0; b < 4; b += 2) if (target == layerId + "/bounds/" + b) { bounds[b] = x; bounds[b + 1] = y; layer["bounds"] = bounds; return true; } }
            if (layer.ContainsKey("center") && target == layerId + "/center")
            {
                layer["center"] = new double[] { x, y };
                return true;
            }
            if (!layer.ContainsKey("use")) continue;
            string component = Text(layer["use"]);
            object definition;
            if (!Dictionary(root["components"]).TryGetValue(component, out definition) || !componentStack.Add(component)) continue;
            bool changed = SetNodeInLayers(Array(definition), layerId + "/component-" + component, target,
                x, y, componentStack);
            componentStack.Remove(component);
            if (changed) return true;
        }
        return false;
    }

    private Tuple<string, bool, bool> ReadLayerMeta(string id, string defaultName)
    {
        Dictionary<string, object> metadata = Dictionary(editor["layers"]);
        object stored;
        if (!metadata.TryGetValue(id, out stored))
            return Tuple.Create(defaultName ?? id, true, false);

        Dictionary<string, object> layer = Dictionary(stored);
        string name = layer.ContainsKey("name") ? Text(layer["name"]) : defaultName ?? id;
        bool visible = !layer.ContainsKey("visible") || Bool(layer["visible"]);
        bool locked = layer.ContainsKey("locked") && Bool(layer["locked"]);
        return Tuple.Create(name, visible, locked);
    }

    private static bool IsAncestorLayer(string ancestorId, string childId)
    {
        return String.Equals(ancestorId, childId, StringComparison.Ordinal)
            || childId.StartsWith(ancestorId + "/component-", StringComparison.Ordinal);
    }

    private static string LayerIdentity(string prefix, int index, Dictionary<string, object> layer)
    { return layer.ContainsKey("editorId") ? prefix + "/custom-" + Text(layer["editorId"]) : prefix + "/layer" + index; }

    private Dictionary<string, object> FindRole(string role)
    {
        foreach (object value in Array(root["roles"]))
        {
            Dictionary<string, object> definition = Dictionary(value);
            if (String.Equals(Text(definition["name"]), role, StringComparison.OrdinalIgnoreCase)) return definition;
        }
        throw new ArgumentException("Unknown cursor role.", "role");
    }

    private void PushUndoIfNotEditing()
    {
        if (transactionStart != null) return;
        PushUndo(GetJson());
        redo.Clear();
    }

    private void PushUndo(string state)
    {
        undo.Push(state);
        while (undo.Count > 50)
        {
            string[] states = undo.ToArray();
            undo.Clear();
            for (int index = 49; index >= 0; index--) undo.Push(states[index]);
        }
    }

    private void Restore(string json)
    {
        root = Deserialize(json);
        editor = GetOrCreateEditor(root);
        renderer = BuildRenderer();
    }

    private VectorCursorRenderer BuildRenderer()
    {
        var unchanged = new List<string>();
        var bindings = new Dictionary<string, Tuple<string, string>>(StringComparer.OrdinalIgnoreCase);
        string reference = null;
        foreach (CursorRoleDefinition role in CursorRoleCatalog.All)
        {
            if (RoleShapeUnchanged(role.Name, sourceCatalog))
            {
                unchanged.Add(role.Name);
                if (role.Name == "Arrow") reference = Path.Combine(Path.GetDirectoryName(catalogPath), "codex-original-cursor.png");
            }
            else if (previousCatalog != null && RoleShapeUnchanged(role.Name, previousCatalog))
            {
                EnsurePreviousAssets();
                // Native output is reusable only with the same paint definition.
                if (!String.Equals(stylesJson, previousStylesJson, StringComparison.Ordinal)) continue;
                unchanged.Add(role.Name);
                bindings[role.Name] = previousAssets[role.Name];
                if (role.Name == "Arrow") reference = Path.Combine(SourceAssetRoot, "revisions", PreviousDefaultFingerprint, "source", "codex-original-cursor.png");
            }
        }
        VectorCursorRenderer result = VectorCursorRenderer.FromJson(Serialize(root), stylesJson, reference, baseFingerprint, unchanged);
        result.BindOriginalAssets(bindings, bindings.ContainsKey("Arrow") ? previousReference : null);
        return result;
    }

    private void EnsurePreviousAssets()
    {
        if (previousAssets != null) return;
        string revisionRoot = Path.Combine(SourceAssetRoot, "revisions", PreviousDefaultFingerprint);
        Dictionary<string, string> hashes;
        try { hashes = VectorCursorRenderer.ReadResourceHashes(revisionRoot); }
        catch (IOException error)
        {
            throw new InvalidDataException("旧版鼠标资源缺失或损坏，未更改系统鼠标。请重新解压完整文件夹。", error);
        }
        if (VectorCursorRenderer.ResourceFingerprint(hashes) != PreviousResourceFingerprint)
            throw new InvalidDataException("旧版鼠标资源缺失或损坏，未更改系统鼠标。请重新解压完整文件夹。");
        previousStylesJson = File.ReadAllText(Path.Combine(revisionRoot, "source", "cursor-render-styles.json"));
        previousReference = Tuple.Create(Path.Combine(revisionRoot, "source", "codex-original-cursor.png"),
            hashes[Path.Combine("source", "codex-original-cursor.png")]);
        previousAssets = new Dictionary<string, Tuple<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (CursorRoleDefinition role in CursorRoleCatalog.All)
        {
            string path = Path.Combine(revisionRoot, "cursors", role.File);
            previousAssets.Add(role.Name, Tuple.Create(path, hashes[Path.Combine("cursors", role.File)]));
        }
    }

    private bool RoleShapeUnchanged(string role, Dictionary<string, object> baseline)
    {
        foreach (string key in new[] { "canvas", "sizes", "animation" })
            if (serializer.Serialize(root[key]) != serializer.Serialize(baseline[key])) return false;
        Dictionary<string, object> current = FindRole(role);
        Dictionary<string, object> original = Dictionary(Array(baseline["roles"]).First(value => Text(Dictionary(value)["name"]) == role));
        if (Serialize(current) != Serialize(original)) return false;
        if (!ComponentsUnchanged(Array(current["layers"]), new HashSet<string>(StringComparer.Ordinal), baseline)) return false;
        foreach (KeyValuePair<string, object> layer in Dictionary(editor["layers"]))
            if (layer.Key.StartsWith(role + "/", StringComparison.Ordinal)
                && !Bool(Dictionary(layer.Value)["visible"])) return false;
        return true;
    }

    private bool ComponentsUnchanged(object[] layers, HashSet<string> visited, Dictionary<string, object> baseline)
    {
        foreach (object value in layers)
        {
            Dictionary<string, object> layer = Dictionary(value);
            object use;
            if (!layer.TryGetValue("use", out use) || !visited.Add(Text(use))) continue;
            object current, original;
            if (!Dictionary(root["components"]).TryGetValue(Text(use), out current)
                || !Dictionary(baseline["components"]).TryGetValue(Text(use), out original)
                || serializer.Serialize(current) != serializer.Serialize(original)) return false;
            if (!ComponentsUnchanged(Array(current), visited, baseline)) return false;
        }
        return true;
    }

    private Dictionary<string, object> Read(string path)
    {
        return Deserialize(File.ReadAllText(path));
    }

    private Dictionary<string, object> Deserialize(string json)
    {
        return Dictionary(serializer.DeserializeObject(json));
    }

    private string Serialize(Dictionary<string, object> document) { return serializer.Serialize(document); }

    private static void WriteAtomically(string path, string contents)
    {
        string directory = Path.GetDirectoryName(path);
        if (!String.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, contents, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private void Validate(Dictionary<string, object> document)
    {
        if (!document.ContainsKey("schemaVersion") || Convert.ToInt32(document["schemaVersion"]) != Schema)
            throw new InvalidDataException("Unsupported vector catalog schema.");
        if (!document.ContainsKey("roles") || !document.ContainsKey("components"))
            throw new InvalidDataException("Vector catalog is incomplete.");
    }

    private bool HasCustomization(Dictionary<string, object> document)
    {
        Dictionary<string, object> source = Read(catalogPath);
        string currentCore = CoreJson(document);
        if (!String.Equals(currentCore, CoreJson(source), StringComparison.Ordinal)) return true;
        Dictionary<string, object> currentEditor = GetOrCreateEditor(document);
        Dictionary<string, object> layerOverrides = Dictionary(currentEditor["layers"]);
        return layerOverrides.Count > 0;
    }

    private string CoreJson(Dictionary<string, object> document)
    {
        var core = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object> entry in document)
            if (!String.Equals(entry.Key, "editor", StringComparison.Ordinal)) core[entry.Key] = entry.Value;
        return Serialize(core);
    }

    private Dictionary<string, object> GetOrCreateEditor(Dictionary<string, object> document)
    {
        object value;
        if (!document.TryGetValue("editor", out value))
        {
            value = new Dictionary<string, object>
            {
                { "schemaVersion", Schema },
                { "layers", new Dictionary<string, object>(StringComparer.Ordinal) }
            };
            document["editor"] = value;
        }
        Dictionary<string, object> result = Dictionary(value);
        object layers;
        if (!result.TryGetValue("layers", out layers))
        {
            layers = new Dictionary<string, object>(StringComparer.Ordinal);
            result["layers"] = layers;
        }
        Dictionary(layers);
        return result;
    }

    private void EnsureNoTransaction()
    {
        if (transactionStart != null) throw new InvalidOperationException("Finish the current edit before undoing or redoing.");
    }

    private static bool IsInvalidUserDocument(Exception error)
    {
        return error is IOException || error is ArgumentException || error is InvalidDataException
            || error is InvalidCastException || error is KeyNotFoundException || error is FormatException
            || error is NullReferenceException || error is InvalidOperationException;
    }

    private static string PrimitiveName(string kind)
    {
        switch (kind)
        {
            case "path": return "路径";
            case "polygon": return "多边形";
            case "line": return "线条";
            case "ellipse": return "椭圆";
            case "spinner": return "等待动画";
            default: return kind;
        }
    }

    private static string Sha256(byte[] bytes)
    {
        using (SHA256 hash = SHA256.Create())
            return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", String.Empty).ToLowerInvariant();
    }

    private static Dictionary<string, object> Dictionary(object value)
    {
        Dictionary<string, object> result = value as Dictionary<string, object>;
        if (result == null) throw new InvalidDataException("Invalid vector catalog object.");
        return result;
    }

    private static object[] Array(object value)
    {
        object[] result = value as object[];
        System.Array typedArray = value as System.Array;
        if (result == null && typedArray != null) result = typedArray.Cast<object>().ToArray();
        if (result == null) throw new InvalidDataException("Invalid vector catalog array.");
        return result;
    }

    private static string Text(object value) { return Convert.ToString(value); }
    private static bool Bool(object value) { return Convert.ToBoolean(value); }
    private static double[] Numbers(object value) { return Array(value).Select(item => Convert.ToDouble(item)).ToArray(); }
    private static double NumberOr(Dictionary<string, object> value, string key, double fallback)
    { return value.ContainsKey(key) ? Convert.ToDouble(value[key]) : fallback; }
}
