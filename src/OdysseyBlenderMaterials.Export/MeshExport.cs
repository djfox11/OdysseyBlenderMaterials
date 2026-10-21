using System.Numerics;
using BfresLibrary;
using BfresLibrary.Helpers;
using OdysseyParticleStudio.Models;
using OdysseyParticleStudio.Smo.Actors;

namespace OdysseyBlenderMaterials.Export;

/// <summary>One mesh posed and skinned on the CPU, with every vertex input the material traces can read.</summary>
public sealed class PosedMesh
{
    public required string Name { get; init; }
    public required ActorModel Owner { get; init; }
    public required Material Material { get; init; }
    public required int SkinCount { get; init; }
    public required uint[] Indices { get; init; }

    /// <summary>Attribute name → (components per vertex, values). Names match the trace's leaves (<c>Nw</c>, <c>Nw_n</c>, …).</summary>
    public required Dictionary<string, (int Components, float[] Values)> Attributes { get; init; }

    public int VertexCount => Attributes["Pw"].Values.Length / 3;
}

/// <summary>
/// Poses an actor as Odyssey Particle Studio's actor player does at a frame (default action, default visibility state,
/// parts on their joints) and skins it: positions and directions end up in game world space, which is also the Blender
/// object's local space.
/// </summary>
public static class MeshExport
{
    /// <summary>The action the studio plays first: "Wait", else the first animation.</summary>
    public static string? DefaultAction(Actor actor) =>
        actor.Body.AnimationNames.Contains("Wait") ? "Wait" : actor.Body.AnimationNames.FirstOrDefault();

    /// <param name="includeHidden">Also the meshes the visibility state hides (an importer that brings in every mesh
    /// wants all their materials).</param>
    public static List<PosedMesh> Pose(Actor actor, string? action, float frame, bool includeHidden = false)
    {
        var meshes = new List<PosedMesh>();
        var body = actor.Body;
        var bodyPose = new Pose(body.Model.Skeleton);
        var animation = action != null ? body.GetAnimation(action) : null;
        float bodyFrame = animation?.NormalizeFrame(frame) ?? 0;
        if (animation != null)
            bodyPose.Apply(animation, bodyFrame);
        var bodyVisibility = Visibility(actor, body, action, frame, animation != null ? bodyFrame : null);
        Add(body, bodyPose, Matrix4x4.Identity, bodyVisibility, includeHidden, meshes);

        foreach (var part in actor.Parts)
        {
            var partPose = new Pose(part.Model.Model.Skeleton);
            var partAnimation = action != null ? part.Model.GetAnimation(action) : null;
            if (partAnimation != null)
                partPose.Apply(partAnimation, partAnimation.NormalizeFrame(frame));
            int joint = part.JointName != null ? body.Model.Skeleton.IndexOf(part.JointName) : -1;
            var world = joint >= 0 ? part.LocalTransform * bodyPose.World[joint] : part.LocalTransform;
            Add(part.Model, partPose, world, Visibility(actor, part.Model, action, frame, null), includeHidden, meshes);
        }
        return meshes;
    }

    /// <summary>Bone visibility: the default visibility state's animation, then the action's (which wins where it has a value).</summary>
    private static Dictionary<string, bool> Visibility(Actor actor, ActorModel model, string? action, float frame, float? skeletalFrame)
    {
        var output = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (actor.DefaultVisibilityState(model) is { } state && model.GetVisibilityAnimation(state) is { } layer)
            layer.Evaluate(layer.NormalizeFrame(frame), output);
        if (action != null && model.GetVisibilityAnimation(action) is { } actionLayer)
            actionLayer.Evaluate(skeletalFrame ?? actionLayer.NormalizeFrame(frame), output);
        return output;
    }

    private static void Add(ActorModel owner, Pose pose, Matrix4x4 world, Dictionary<string, bool> visibility, bool includeHidden,
        List<PosedMesh> into)
    {
        var model = owner.Model;
        var source = model.Source ?? throw new InvalidDataException($"{owner.ArchiveName}: model has no BFRES source");
        foreach (var mesh in model.Meshes)
        {
            var bone = model.Skeleton.Bones[mesh.Bone];
            if (!includeHidden && !(visibility.TryGetValue(bone.Name, out bool visible) ? visible : bone.Visible))
                continue;
            var shape = mesh.Source ?? throw new InvalidDataException($"{mesh.Name}: no BFRES shape");
            into.Add(Skin(owner, source, shape, mesh, model.Skeleton, pose, world));
        }
    }

    private static PosedMesh Skin(ActorModel owner, Model source, Shape shape, MeshData mesh, SkeletonData skeleton, Pose pose, Matrix4x4 world)
    {
        var helper = new VertexBufferHelper(source.VertexBuffers[shape.VertexBufferIndex], Syroot.BinaryData.ByteOrder.LittleEndian);
        Syroot.Maths.Vector4F[] Attr(string name) => helper.Contains(name) ? helper[name].Data : [];
        var t0 = Attr("_t0");
        var u0 = Attr("_u0");
        var u1 = Attr("_u1");
        var c0 = Attr("_c0");
        var p0 = Attr("_p0");
        var u2 = Attr("_u2");
        var t1 = Attr("_t1");
        int skinCount = shape.VertexSkinCount;
        int n = mesh.Positions.Length;

        var pw = new float[n * 3];
        var nw = new float[n * 3];
        var nwn = new float[n * 3];
        var tw = new float[n * 3];
        var twn = new float[n * 3];
        var sign = new float[n];
        var bw = new float[n * 3];
        var bwn = new float[n * 3];
        var uv0 = new float[n * 2];
        var uv1 = new float[n * 2];
        var color = new float[n * 4];
        var position = new float[n * 3];
        var uv2 = new float[n * 2];
        var tangent1 = new float[n * 4];

        for (int v = 0; v < n; v++)
        {
            // MeshData holds bind-pose model space (rigid and unskinned vertices already moved there); tangents are read
            // raw, so rigid/unskinned ones get the same bind transform as their normals.
            var tangent4 = v < t0.Length ? new Vector4(t0[v].X, t0[v].Y, t0[v].Z, t0[v].W) : new Vector4(0, 0, 0, 1);
            var tangent = new Vector3(tangent4.X, tangent4.Y, tangent4.Z);
            if (skinCount <= 1)
                tangent = Vector3.TransformNormal(tangent, skeleton.BindWorld[mesh.BoneIndices[v * 4]]);

            Vector3 p = Vector3.Zero, normal = Vector3.Zero, t = Vector3.Zero;
            for (int k = 0; k < 4; k++)
            {
                float weight = mesh.BoneWeights[v * 4 + k];
                if (weight == 0)
                    continue;
                var skin = pose.Skinning[mesh.BoneIndices[v * 4 + k]] * world;
                p += weight * Vector3.Transform(mesh.Positions[v], skin);
                normal += weight * Vector3.TransformNormal(mesh.Normals[v], skin);
                t += weight * Vector3.TransformNormal(tangent, skin);
            }
            var normalN = Normalise(normal);
            var tangentN = Normalise(t);
            var bitangent = Vector3.Cross(normalN, tangentN) * tangent4.W;

            Put(pw, v, p);
            Put(nw, v, normal);
            Put(nwn, v, normalN);
            Put(tw, v, t);
            Put(twn, v, tangentN);
            sign[v] = tangent4.W;
            Put(bw, v, bitangent);
            Put(bwn, v, Normalise(bitangent));
            // Missing attributes read as the studio binds them: white vertex colour, zero otherwise.
            (uv0[v * 2], uv0[v * 2 + 1]) = v < u0.Length ? (u0[v].X, u0[v].Y) : (0, 0);
            (uv1[v * 2], uv1[v * 2 + 1]) = v < u1.Length ? (u1[v].X, u1[v].Y) : (0, 0);
            (uv2[v * 2], uv2[v * 2 + 1]) = v < u2.Length ? (u2[v].X, u2[v].Y) : (0, 0);
            (color[v * 4], color[v * 4 + 1], color[v * 4 + 2], color[v * 4 + 3]) = v < c0.Length ? (c0[v].X, c0[v].Y, c0[v].Z, c0[v].W) : (1, 1, 1, 1);
            // Raw attributes some programs read in the fragment stage (per-vertex effects inlined there).
            (position[v * 3], position[v * 3 + 1], position[v * 3 + 2]) = v < p0.Length ? (p0[v].X, p0[v].Y, p0[v].Z) : (0, 0, 0);
            (tangent1[v * 4], tangent1[v * 4 + 1], tangent1[v * 4 + 2], tangent1[v * 4 + 3]) = v < t1.Length ? (t1[v].X, t1[v].Y, t1[v].Z, t1[v].W) : (0, 0, 0, 0);
        }

        return new PosedMesh
        {
            Name = mesh.Name,
            Owner = owner,
            Material = source.Materials[mesh.MaterialIndex],
            SkinCount = skinCount,
            Indices = mesh.Indices,
            Attributes = new()
            {
                ["Pw"] = (3, pw),
                ["Nw"] = (3, nw),
                ["Nw_n"] = (3, nwn),
                ["Tw"] = (3, tw),
                ["Tw_n"] = (3, twn),
                ["tangentSign"] = (1, sign),
                ["Bw"] = (3, bw),
                ["Bw_n"] = (3, bwn),
                ["aTexCoord0"] = (2, uv0),
                ["aTexCoord1"] = (2, uv1),
                ["aColor"] = (4, color),
                ["aPosition"] = (3, position),
                ["aTexCoord2"] = (2, uv2),
                ["aTangent1"] = (4, tangent1),
            },
        };
    }

    private static Vector3 Normalise(Vector3 v) => v.LengthSquared() > 0 ? Vector3.Normalize(v) : v;

    private static void Put(float[] array, int v, Vector3 value)
    {
        array[v * 3] = value.X;
        array[v * 3 + 1] = value.Y;
        array[v * 3 + 2] = value.Z;
    }
}
