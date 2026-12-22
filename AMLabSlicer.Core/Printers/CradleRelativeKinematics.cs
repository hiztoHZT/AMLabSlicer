namespace AMLabSlicer.Core.Printers;
// Workpiece Z up; input XYZ in mm, AB in degrees. Task is position plus unit axis.
public static class CradleRelativeKinematics
{
 public const string TrialPrinterId = "fcfff03d95934e7e8d78fec9206510e1";
 public const string LongNozzlePrinterId = "e9f3573f73774c22a7c3d4def7852539";

 public static bool IsTrialPrinter(string id) => id is TrialPrinterId or LongNozzlePrinterId;

 // Reuse the ABI buffers when evaluating a series of display samples.
 public sealed class Sampler
 {
  private readonly double[] joints = new double[5];
  private readonly double[] task = new double[6];
  private readonly double[] jacobianScratch = new double[30];

  public (MachineVector Position, MachineVector Axis) Forward(double x, double y, double z, double a, double b)
  {
   joints[0] = x; joints[1] = y; joints[2] = z; joints[3] = a; joints[4] = b;
   NativeKinematics.Check(NativeKinematics.amlab_relative(joints, task, jacobianScratch));
   return (new(task[0], task[1], task[2]), new(task[3], task[4], task[5]));
  }
 }

 static (double[] Task,double[] J) Evaluate(double[] q){
  if(q.Length!=5)throw new ArgumentException("Expected XYZAB array.");
  var task=new double[6];var j=new double[30];
  NativeKinematics.Check(NativeKinematics.amlab_relative(q,task,j));return(task,j);
 }
 public static double[] Forward(double[] q)=>Evaluate(q).Task;
 public static double[,] Jacobian(double[] q){
  var flat=Evaluate(q).J;var result=new double[6,5];
  for(int row=0;row<6;row++)for(int col=0;col<5;col++)result[row,col]=flat[row*5+col];
  return result;
 }
}
